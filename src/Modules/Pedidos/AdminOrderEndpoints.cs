using MercadoYa.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace MercadoYa.Modules.Pedidos;

public static class AdminOrderEndpoints
{
    /// /api/v1/admin/orders/**: solo rol admin (sin token 401, sin rol 403).
    public static IEndpointRouteBuilder MapAdminOrderEndpoints(this IEndpointRouteBuilder v1)
    {
        var g = v1.MapGroup("/admin/orders").RequireAuthorization(Policies.Admin).WithTags("Admin - Pedidos");

        // Listado paginado, mas nuevos primero. ?status=Confirmado filtra por estado.
        g.MapGet("", async (AdminOrderService svc, string? status, CancellationToken ct, int page = 1, int pageSize = AdminOrderService.DefaultPageSize) =>
        {
            var (result, error) = await svc.ListAsync(status, page, pageSize, ct);
            return result is null
                ? Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = [error!] })
                : Results.Ok(result);
        }).WithSummary("Listar pedidos")
          .WithDescription("Pedidos de todos los clientes, los más nuevos primero. `status` filtra por estado (Pendiente, Confirmado, Rechazado, Entregado o Cancelado).")
          .Produces<AdminOrderPage>(StatusCodes.Status200OK)
          .ProducesValidationProblem();

        g.MapGet("/{id:guid}", async (Guid id, AdminOrderService svc, CancellationToken ct) =>
            await svc.GetAsync(id, ct) is { } order ? Results.Ok(order) : NotFound(id))
            .WithSummary("Ver un pedido")
            .Produces<OrderResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Historial de estados: quien cambio el pedido, de que estado a cual, por que motivo y cuando.
        g.MapGet("/{id:guid}/history", async (Guid id, AdminOrderService svc, CancellationToken ct) =>
            await svc.HistoryAsync(id, ct) is { } history ? Results.Ok(history) : NotFound(id))
            .WithSummary("Historial de estados de un pedido")
            .WithDescription("Una entrada por cada cambio de estado, de la más vieja a la más nueva: el alta del pedido (sin estado anterior), su confirmación o rechazo (con el motivo) y los cambios del admin. Cada entrada indica quién lo hizo: el cliente o un admin (con su nombre y su id de Keycloak) o el sistema (la SAGA del worker o el checkout de la API, sin id). Si el admin cancela, `note` trae el motivo que escribió.")
            .Produces<IReadOnlyList<OrderStatusChangeResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound);

        // Confirmado -> Entregado | Cancelado (cancelar devuelve el cobro y libera el stock).
        g.MapPatch("/{id:guid}/status", async (Guid id, ChangeOrderStatusRequest body, HttpContext http, AdminOrderService svc, CancellationToken ct) =>
        {
            var r = await svc.ChangeStatusAsync(id, body.Status, ct, TokenUser.DisplayName(http.User, "Admin"), TokenUser.Id(http.User), body.Note);
            return r.Outcome switch
            {
                ChangeStatusOutcome.Changed => Results.Ok(r.Order),
                ChangeStatusOutcome.NotFound => NotFound(id),
                ChangeStatusOutcome.InvalidStatus => Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = [r.Detail!] }),
                ChangeStatusOutcome.InvalidNote => Results.ValidationProblem(new Dictionary<string, string[]> { ["note"] = [r.Detail!] }),
                ChangeStatusOutcome.InvalidTransition => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Transicion no permitida", detail: r.Detail),
                ChangeStatusOutcome.Busy => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Pedido en uso", detail: r.Detail),
                _ => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Pagos no disponible", detail: r.Detail),   // RefundFailed
            };
        }).WithSummary("Cambiar el estado de un pedido")
          .WithDescription("Solo desde Confirmado: pasa a `Entregado` o `Cancelado`. Cancelar exige `note` (el motivo), devuelve el cobro y libera el stock reservado; toda `note` que se mande, al cancelar o al entregar, debe tener de 3 a 200 caracteres (si no, responde 400 y no se toca nada); si Pagos no responde, el pedido sigue Confirmado y responde 503 para reintentar. Si el cobro ya se devolvió y es Inventario el que no responde, el pedido queda Cancelado igual y el worker libera el stock apenas Inventario vuelva (no hace falta reintentar). El cambio se hace con el pedido bloqueado: si dos personas lo cambian a la vez, la segunda recibe 409 (el pedido ya cambió de estado, o sigue en uso por otro cambio). Cualquier otro cambio también responde 409. El historial guarda quién lo hizo (nombre e id de su token) y el motivo.")
          .Produces<OrderResponse>(StatusCodes.Status200OK)
          .ProducesValidationProblem()
          .ProducesProblem(StatusCodes.Status404NotFound)
          .ProducesProblem(StatusCodes.Status409Conflict)
          .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return v1;
    }

    private static IResult NotFound(Guid id) =>
        Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Pedido no encontrado", detail: $"No existe el pedido {id}.");
}
