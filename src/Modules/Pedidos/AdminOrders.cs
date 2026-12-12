using MercadoYa.Shared;
using Microsoft.Extensions.Logging;

namespace MercadoYa.Modules.Pedidos;

// ---- DTOs de la API de admin de pedidos (/api/v1/admin/orders) ----
/// DeliveryMethod (Retiro o Envio) va en el listado para saber de un vistazo que pedidos hay que despachar; la direccion y el contacto
/// estan en el detalle (GET /admin/orders/{id}).
public sealed record AdminOrderSummary(Guid Id, string BuyerName, string Status, string? Reason, long TotalCents,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int ItemCount, string DeliveryMethod);
public sealed record AdminOrderPage(IReadOnlyList<AdminOrderSummary> Items, int Page, int PageSize, int Total);
/// PATCH /admin/orders/{id}/status. Solo se aceptan "Entregado" y "Cancelado". Note es el motivo: obligatorio al cancelar y opcional al
/// marcar como entregado; si se manda, en los dos casos debe tener de 3 a 200 caracteres (los mismos limites que el CHECK de la tabla).
public sealed record ChangeOrderStatusRequest(string? Status, string? Note = null);
/// Una fila del historial de estados (GET /admin/orders/{id}/history). From es null en el alta del pedido; ActorType es Cliente,
/// Admin o Sistema, ActorName el nombre de la persona o del componente, ActorId el id de Keycloak de la persona (null si lo hizo el
/// sistema) y Note el motivo escrito por el admin.
public sealed record OrderStatusChangeResponse(string? From, string To, string? Reason, string ActorType, string ActorName, string? ActorId,
    string? Note, DateTimeOffset At);

/// Puerto de acceso de admin a los pedidos (de cualquier usuario). Lo implementa EfOrderRepository.
public interface IAdminOrderRepository
{
    /// Pedidos mas nuevos primero, con filtro opcional por estado.
    Task<(IReadOnlyList<Order> Items, int Total)> ListAsync(OrderStatus? status, int page, int pageSize, CancellationToken ct);
    /// Pedido con sus items, solo para consultarlo.
    Task<Order?> FindAsync(Guid orderId, CancellationToken ct);
    /// Historial de estados del pedido, en el orden en que se escribio (del mas viejo al mas nuevo); null si el pedido no existe.
    Task<IReadOnlyList<OrderStatusChange>?> HistoryAsync(Guid orderId, CancellationToken ct);
    /// Empieza un cambio de estado: devuelve el pedido (null si no existe) con su fila BLOQUEADA hasta que se libere el resultado.
    /// Un segundo cambio sobre el mismo pedido espera, y cuando entra ve el estado ya cambiado. Lanza OrderBusyException si la
    /// espera pasa de 30 s.
    Task<IOrderChange?> BeginChangeAsync(Guid orderId, CancellationToken ct);
    /// Baja la marca StockReleasePending de un pedido Cancelado cuyo stock ya se libero. Devuelve false si ya no la tenia.
    Task<bool> MarkStockReleasedAsync(Guid orderId, CancellationToken ct);
}

/// Un cambio de estado en curso: el pedido con la fila bloqueada (SELECT ... FOR UPDATE dentro de una transaccion). Si se libera sin
/// llamar a CommitAsync no se guarda nada y el bloqueo se suelta.
public interface IOrderChange : IAsyncDisposable
{
    Order Order { get; }
    /// Escribe lo que se le hizo al pedido (estado e historial) DENTRO de la transaccion, sin confirmarla: la base aplica ahora todas
    /// sus restricciones. Si algo no cumple, lanza la excepcion y se descarta todo con la liberacion del resultado. Se llama antes de
    /// devolver el cobro o liberar el stock, que no se pueden deshacer: asi ninguna restriccion puede fallar despues de esos efectos.
    Task SaveAsync(CancellationToken ct);
    /// Confirma la transaccion (guardando antes lo que falte) y suelta el bloqueo.
    Task CommitAsync(CancellationToken ct);
}

/// Otro cambio sobre el mismo pedido sigue en curso despues de esperarlo el tiempo maximo.
public sealed class OrderBusyException(Exception? inner = null) : Exception("El pedido esta siendo modificado por otra persona.", inner);

public enum ChangeStatusOutcome { Changed, NotFound, InvalidStatus, InvalidNote, InvalidTransition, Busy, RefundFailed }
/// StockReleasePending = el pedido quedo Cancelado y el cobro devuelto, pero Inventario no respondio: el stock lo libera el worker despues.
public sealed record ChangeStatusResult(ChangeStatusOutcome Outcome, OrderResponse? Order = null, string? Detail = null, bool StockReleasePending = false);

/// Gestion de pedidos por el administrador: listar y pasar un pedido Confirmado a Entregado o Cancelado.
/// Todo el cambio ocurre con la fila del pedido bloqueada: si dos admins (o dos clics) cambian el mismo pedido a la vez, el segundo
/// espera, ve el estado nuevo y recibe 409. Sin el bloqueo los dos verian Confirmado, y "Cancelado" devolveria el cobro de un pedido
/// que el otro acaba de entregar; un UPDATE condicional al final no alcanza porque la devolucion ya se habria hecho.
/// Cancelar devuelve el cobro (Payments.RefundOrder) y libera el stock, las dos operaciones idempotentes. Orden:
/// 1) se devuelve el cobro; 2) se confirma el pedido como Cancelado, ya con la marca StockReleasePending, y se suelta el bloqueo;
/// 3) recien despues se libera el stock y se baja la marca.
/// - Si falla la devolucion no se toco nada: el pedido sigue Confirmado, con su cobro, y el admin puede reintentar sin riesgo.
/// - Despues de devolver el cobro no hay vuelta atras (la plata ya esta devuelta) y dejar el pedido Confirmado permitiria entregarlo con
///   el cobro devuelto. Por eso el pedido se confirma como Cancelado ANTES de llamar a Inventario: la ventana en que puede quedar
///   Confirmado con el cobro devuelto es solo la que hay entre la respuesta de Pagos y el commit (milisegundos), y no incluye la
///   llamada a Inventario, que puede tardar o fallar. Si Inventario falla (o se cae el proceso despues del commit), el pedido queda
///   Cancelado con la marca puesta: lo peor es stock retenido de mas por un rato, y el worker lo libera apenas Inventario responda
///   (PendingStockReleaseSweeper).
/// Se devuelve primero la plata y despues el stock: al reves el stock quedaria a la venta mientras el pedido sigue Confirmado.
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
            o.TotalCents, o.CreatedAt, o.UpdatedAt, o.Items.Count, o.DeliveryMethod.ToString())).ToList();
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
            h.ActorType.ToString(), h.ActorName, h.ActorId, h.Note, h.CreatedAt)).ToList();
    }

    /// Regla de la nota (el motivo): vacia o solo espacios = sin nota (clean null, valido); si no, sin espacios sobrantes, de 3 a 200
    /// CARACTERES (un emoji cuenta uno, como en la base) y texto que la base pueda guardar. Es exactamente el CHECK de
    /// OrderStatusHistory.Note, y vale para toda nota que se mande, no solo al cancelar. Publica porque un test la compara con la tabla.
    public static bool TryCleanNote(string? note, out string? clean, out string? error)
    {
        clean = null;
        error = null;
        if (string.IsNullOrWhiteSpace(note)) return true;
        var trimmed = note.Trim();
        var length = PgText.Length(trimmed);
        if (!PgText.IsSafe(trimmed) || length < OrderActor.MinNoteLength || length > OrderActor.MaxNoteLength)
        {
            error = $"El motivo debe tener de {OrderActor.MinNoteLength} a {OrderActor.MaxNoteLength} caracteres y no puede incluir caracteres de control.";
            return false;
        }
        clean = trimmed;
        return true;
    }

    /// adminName y adminId salen del token del admin y quedan en el historial del pedido. note es el motivo: al cancelar es
    /// obligatorio; al marcar como entregado es opcional. Si se manda, de 3 a 200 caracteres (contados como la base).
    /// Orden: 1) se valida todo (la nota exactamente como la tabla); 2) con el pedido bloqueado se registra el cambio en la transaccion
    /// y la base lo valida; 3) recien ahi, al cancelar, se devuelve el cobro, que no se puede deshacer, asi que va despues de todo lo que
    /// podia fallar por datos; 4) se confirma la transaccion (al cancelar, con la marca de stock pendiente) y se suelta el bloqueo;
    /// 5) al cancelar, se libera el stock y se baja la marca (ver la descripcion de la clase).
    public async Task<ChangeStatusResult> ChangeStatusAsync(Guid orderId, string? requested, CancellationToken ct,
        string? adminName = null, string? adminId = null, string? note = null)
    {
        if (!TryParseStatus(requested, out var to) || to is not (OrderStatus.Entregado or OrderStatus.Cancelado))
            return new(ChangeStatusOutcome.InvalidStatus, Detail: "El estado debe ser Entregado o Cancelado.");

        if (!TryCleanNote(note, out var cleanNote, out var noteError))
            return new(ChangeStatusOutcome.InvalidNote, Detail: noteError);
        if (to == OrderStatus.Cancelado && cleanNote is null)
            return new(ChangeStatusOutcome.InvalidNote, Detail: $"Para cancelar un pedido hay que indicar el motivo ({OrderActor.MinNoteLength} a {OrderActor.MaxNoteLength} caracteres).");

        IOrderChange? change;
        try { change = await orders.BeginChangeAsync(orderId, ct); }
        catch (OrderBusyException)
        {
            return new(ChangeStatusOutcome.Busy, Detail: "El pedido esta siendo modificado por otra persona. Reintenta en unos segundos.");
        }
        if (change is null) return new(ChangeStatusOutcome.NotFound);
        await using var _locked = change;   // si no se llega al commit, se suelta el bloqueo sin guardar nada

        var order = change.Order;
        if (order.Status != OrderStatus.Confirmado)
            return new(ChangeStatusOutcome.InvalidTransition,
                Detail: $"El pedido esta {order.Status}; solo un pedido Confirmado puede pasar a {to}.");

        // El cambio se escribe en la transaccion ANTES de tocar la plata o el stock: si la base lo rechaza (una restriccion que la API no
        // previo) se lanza aca, con el cobro y el stock intactos. Si despues falla una devolucion, se libera el resultado sin confirmar y
        // la base descarta el cambio: el pedido sigue Confirmado, como antes de empezar.
        order.TryTransition(to, actor: OrderActor.Admin(adminName, adminId), note: cleanNote);
        await change.SaveAsync(ct);

        if (to == OrderStatus.Cancelado)
        {
            // Desde la devolucion hasta el commit no se usa el token de la request: si el admin cierra la pestaña a mitad de camino, la
            // plata ya devuelta quedaria con el pedido todavia Confirmado (el rollback descartaria el cambio). Cada llamada tiene su timeout.
            ct = CancellationToken.None;
            if (await RefundAsync(order, ct) is { } refundFailure) return refundFailure;
            // El cobro ya esta devuelto: el pedido se confirma como Cancelado pase lo que pase con el stock. La marca se guarda junto con
            // el estado y se baja cuando Inventario libera el stock.
            order.StockReleasePending = true;
        }

        await change.CommitAsync(ct);   // desde aca el pedido esta confirmado y su fila ya no esta bloqueada

        var stockPending = to == OrderStatus.Cancelado && !await ReleaseStockAsync(order);
        return new(ChangeStatusOutcome.Changed, CheckoutService.ToResponse(order), StockReleasePending: stockPending);
    }

    /// Libera el stock de un pedido que ya quedo Cancelado y baja la marca StockReleasePending. true = hecho. Si Inventario falla no
    /// es un error de la cancelacion (el pedido ya esta Cancelado y el cobro devuelto): la marca queda y el worker lo reintenta.
    /// Tampoco lo es que falle bajar la marca: el stock ya volvio y el barredor repite la liberacion, que es idempotente, y la baja.
    private async Task<bool> ReleaseStockAsync(Order order)
    {
        try { await stock.ReleaseAsync(order.Id, StockReleaseReason.Cancelacion, CancellationToken.None); }
        catch (Exception ex)
        {
            logger.LogError(ex, "No se pudo liberar el stock al cancelar el pedido {OrderId}: queda Cancelado con el stock pendiente y el worker lo reintenta", order.Id);
            return false;
        }
        try { await orders.MarkStockReleasedAsync(order.Id, CancellationToken.None); }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "El stock del pedido cancelado {OrderId} se libero, pero no se pudo bajar la marca de stock pendiente: el worker la baja", order.Id);
            return false;
        }
        return true;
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
