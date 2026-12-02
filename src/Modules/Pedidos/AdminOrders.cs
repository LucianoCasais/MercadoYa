using MercadoYa.Shared;
using Microsoft.Extensions.Logging;

namespace MercadoYa.Modules.Pedidos;

// ---- DTOs de la API de admin de pedidos (/api/v1/admin/orders) ----
public sealed record AdminOrderSummary(Guid Id, string BuyerName, string Status, string? Reason, long TotalCents,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int ItemCount);
public sealed record AdminOrderPage(IReadOnlyList<AdminOrderSummary> Items, int Page, int PageSize, int Total);
/// PATCH /admin/orders/{id}/status. Solo se aceptan "Entregado" y "Cancelado".
public sealed record ChangeOrderStatusRequest(string? Status);
/// Una fila del historial de estados (GET /admin/orders/{id}/history). From es null en el alta del pedido; ActorType es Cliente,
/// Admin o Sistema y ActorName el nombre de la persona o del componente.
public sealed record OrderStatusChangeResponse(string? From, string To, string? Reason, string ActorType, string ActorName, DateTimeOffset At);

/// Puerto de acceso de admin a los pedidos (de cualquier usuario). Lo implementa EfOrderRepository.
public interface IAdminOrderRepository
{
    /// Pedidos mas nuevos primero, con filtro opcional por estado.
    Task<(IReadOnlyList<Order> Items, int Total)> ListAsync(OrderStatus? status, int page, int pageSize, CancellationToken ct);
    /// Pedido con sus items, rastreado para poder guardarlo despues de cambiarle el estado.
    Task<Order?> FindAsync(Guid orderId, CancellationToken ct);
    /// Historial de estados del pedido, en el orden en que se escribio (del mas viejo al mas nuevo); null si el pedido no existe.
    Task<IReadOnlyList<OrderStatusChange>?> HistoryAsync(Guid orderId, CancellationToken ct);
    Task SaveAsync(CancellationToken ct);
}

public enum ChangeStatusOutcome { Changed, NotFound, InvalidStatus, InvalidTransition, StockReleaseFailed, RefundFailed }
public sealed record ChangeStatusResult(ChangeStatusOutcome Outcome, OrderResponse? Order = null, string? Detail = null);

/// Gestion de pedidos por el administrador: listar y pasar un pedido Confirmado a Entregado o Cancelado.
/// Cancelar devuelve el cobro (Payments.RefundOrder) y libera el stock, las dos operaciones idempotentes, ANTES de cambiar el
/// estado: si alguna falla el pedido sigue Confirmado y el admin puede reintentar sin riesgo de devolver o liberar dos veces.
/// Se devuelve primero la plata y despues el stock: si lo segundo falla, lo peor que queda es stock retenido de mas (se arregla
/// reintentando); al reves, el stock quedaria a la venta mientras el pedido sigue Confirmado.
public sealed class AdminOrderService(IAdminOrderRepository orders, IStockClient stock, IPaymentRefunds refunds, ILogger<AdminOrderService> logger)
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    /// Acepta el nombre del estado sin distinguir mayusculas; rechaza numeros y valores desconocidos.
    public static bool TryParseStatus(string? text, out OrderStatus status)
    {
        status = default;
        var t = text?.Trim();
        return !string.IsNullOrEmpty(t) && !int.TryParse(t, out _) && Enum.TryParse(t, ignoreCase: true, out status) && Enum.IsDefined(status);
    }

    public async Task<(AdminOrderPage? Page, string? Error)> ListAsync(string? status, int page, int pageSize, CancellationToken ct)
    {
        OrderStatus? filter = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (!TryParseStatus(status, out var s)) return (null, "El estado no es valido (Pendiente, Confirmado, Rechazado, Entregado o Cancelado).");
            filter = s;
        }
        // Mismo tope de pagina que el catalogo: sin el, (page - 1) * pageSize desborda el int y PostgreSQL responde 500 (OFFSET negativo).
        (page, pageSize) = Paging.Normalize(page, pageSize, DefaultPageSize, MaxPageSize);

        var (items, total) = await orders.ListAsync(filter, page, pageSize, ct);
        var summaries = items.Select(o => new AdminOrderSummary(o.Id, o.BuyerName, o.Status.ToString(), o.Reason?.ToString(),
            o.TotalCents, o.CreatedAt, o.UpdatedAt, o.Items.Count)).ToList();
        return (new AdminOrderPage(summaries, page, pageSize, total), null);
    }

    public async Task<OrderResponse?> GetAsync(Guid orderId, CancellationToken ct)
    {
        var order = await orders.FindAsync(orderId, ct);
        return order is null ? null : CheckoutService.ToResponse(order);
    }

    /// Historial de estados del pedido (quien lo cambio, de que estado a cual, por que motivo y cuando); null si no existe.
    public async Task<IReadOnlyList<OrderStatusChangeResponse>?> HistoryAsync(Guid orderId, CancellationToken ct)
    {
        var history = await orders.HistoryAsync(orderId, ct);
        return history?.Select(h => new OrderStatusChangeResponse(h.FromStatus?.ToString(), h.ToStatus.ToString(), h.Reason?.ToString(),
            h.ActorType.ToString(), h.ActorName, h.CreatedAt)).ToList();
    }

    /// adminName es el nombre del admin que hace el cambio (sale de su token); queda en el historial del pedido.
    public async Task<ChangeStatusResult> ChangeStatusAsync(Guid orderId, string? requested, CancellationToken ct, string? adminName = null)
    {
        if (!TryParseStatus(requested, out var to) || to is not (OrderStatus.Entregado or OrderStatus.Cancelado))
            return new(ChangeStatusOutcome.InvalidStatus, Detail: "El estado debe ser Entregado o Cancelado.");

        var order = await orders.FindAsync(orderId, ct);
        if (order is null) return new(ChangeStatusOutcome.NotFound);
        if (order.Status != OrderStatus.Confirmado)
            return new(ChangeStatusOutcome.InvalidTransition,
                Detail: $"El pedido esta {order.Status}; solo un pedido Confirmado puede pasar a {to}.");

        if (to == OrderStatus.Cancelado)
        {
            if (await RefundAsync(order, ct) is { } refundFailure) return refundFailure;

            try { await stock.ReleaseAsync(order.Id, StockReleaseReason.Cancelacion, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "No se pudo liberar el stock al cancelar el pedido {OrderId}", order.Id);
                return new(ChangeStatusOutcome.StockReleaseFailed, Detail: "No se pudo liberar el stock, el pedido no se cancelo. Reintenta.");
            }
        }

        order.TryTransition(to, actor: OrderActor.Admin(adminName));
        await orders.SaveAsync(ct);
        return new(ChangeStatusOutcome.Changed, CheckoutService.ToResponse(order));
    }

    /// Devuelve el cobro del pedido. null = listo para seguir cancelando; si no, el resultado con el que se corta la cancelacion.
    private async Task<ChangeStatusResult?> RefundAsync(Order order, CancellationToken ct)
    {
        RefundOutcome outcome;
        try { outcome = await refunds.RefundAsync(order.Id, order.TotalCents, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "No se pudo devolver el cobro al cancelar el pedido {OrderId}", order.Id);
            outcome = RefundOutcome.Unavailable;
        }

        switch (outcome)
        {
            case RefundOutcome.Refunded:
                return null;
            case RefundOutcome.NothingCharged:
                // Un pedido Confirmado siempre tiene el cobro aprobado: esto no deberia pasar. Se registra y se sigue, porque
                // no hay plata que devolver y trabar la cancelacion no ayuda a nadie.
                logger.LogWarning("El pedido Confirmado {OrderId} no tenia un cobro aprobado que devolver", order.Id);
                return null;
            default:
                return new(ChangeStatusOutcome.RefundFailed, Detail: "No se pudo devolver el cobro, el pedido no se cancelo. Reintenta.");
        }
    }
}
