using System.Security.Claims;
using MercadoYa.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace MercadoYa.Modules.Pedidos;

public static class CheckoutEndpoints
{
    /// POST /orders: solo rol cliente. El userId sale del claim `sub` del token, nunca del cuerpo.
    /// Header obligatorio Idempotency-Key. Modo Sync: 200 con el pedido ya en su estado final. Modo Async: 202 con el
    /// pedido Pendiente (el resultado se consulta con GET /orders/{id}); 503 si RabbitMQ no recibio el mensaje.
    public static IEndpointRouteBuilder MapCheckoutEndpoints(this IEndpointRouteBuilder v1)
    {
        v1.MapPost("/orders", async (CreateOrderRequest body, HttpContext http, CheckoutService checkout, CancellationToken ct) =>
        {
            var userId = http.User.FindFirst("sub")?.Value ?? http.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userId)) return Results.Unauthorized();

            var key = http.Request.Headers[MercadoYa.Shared.Headers.IdempotencyKey].ToString();
            var correlationId = http.Request.Headers["X-Correlation-Id"].ToString() is { Length: > 0 } c ? c : http.TraceIdentifier;
            var result = await checkout.PlaceAsync(userId, key, body, ct, BuyerInfo.From(http.User), correlationId);
            if (result.BrokerDown)
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Servicio no disponible", detail: "No pudimos enviar el pedido a procesar. Probá de nuevo en unos minutos.");
            if (result.PriceChanged)
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Los precios cambiaron", detail: result.Error,
                    extensions: new Dictionary<string, object?> { ["code"] = "PriceChanged", ["currentTotalCents"] = result.CurrentTotalCents });
            if (result.KeyReused)
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Clave de idempotencia reutilizada", detail: result.Error);
            if (!result.IsValid)
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Pedido invalido", detail: result.Error);
            return result.Accepted
                ? Results.Accepted($"/api/v1/orders/{result.Order!.Id}", result.Order)
                : Results.Ok(result.Order);
        }).RequireAuthorization(Policies.Cliente).WithTags("Pedidos")
          .WithMetadata(new RequiresIdempotencyKey())
          .WithSummary("Crear un pedido (checkout)")
          .WithDescription("Crea el pedido con los precios actuales y lo deja Pendiente. El cuerpo lleva hasta 50 líneas de producto y cantidad (hasta 99 por producto) y los datos de entrega: `deliveryMethod` (`Retiro` en el local o `Envio` a domicilio), `deliveryAddress` (obligatoria solo con `Envio`: 5 a 200 caracteres; con `Retiro` se ignora), `contactPhone` (8 a 15 dígitos) y `contactEmail`, siempre obligatorios; si falta alguno o es inválido responde 400. " +
                           "202: el pedido se aceptó y lo resuelve el worker; el resultado se consulta con `GET /orders/{id}`. " +
                           "200: el pedido ya existía (reintento con el mismo `Idempotency-Key` y el mismo contenido: no se duplica). 409: ese `Idempotency-Key` ya se usó para un pedido con otro contenido (hay que usar una clave nueva), o bien `expectedTotalCents` (el total que vio el cliente, opcional) ya no coincide con los precios actuales: en ese caso no se crea nada y la respuesta trae `code: PriceChanged` y `currentTotalCents`. 503: no se pudo enviar el pedido a procesar (el pedido queda Rechazado).")
          .Produces<OrderResponse>(StatusCodes.Status202Accepted)
          .Produces<OrderResponse>(StatusCodes.Status200OK)
          .ProducesProblem(StatusCodes.Status400BadRequest)
          .ProducesProblem(StatusCodes.Status409Conflict)
          .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        // GET /orders/{id}: seguimiento. Solo el dueño del pedido; si es de otro usuario responde 404 (no revela que existe).
        v1.MapGet("/orders/{id:guid}", async (Guid id, HttpContext http, CheckoutService checkout, CancellationToken ct) =>
        {
            var userId = http.User.FindFirst("sub")?.Value ?? http.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userId)) return Results.Unauthorized();
            return await checkout.GetAsync(userId, id, ct) is { } order
                ? Results.Ok(order)
                : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Pedido no encontrado", detail: $"No existe el pedido {id}.");
        }).RequireAuthorization(Policies.Cliente).WithTags("Pedidos")
          .WithSummary("Consultar un pedido")
          .WithDescription("Seguimiento del pedido: estado (Pendiente, Confirmado, Rechazado, Entregado o Cancelado), motivo del rechazo e ítems. Solo lo ve su dueño; el de otro usuario responde 404.")
          .Produces<OrderResponse>(StatusCodes.Status200OK)
          .ProducesProblem(StatusCodes.Status404NotFound);
        return v1;
    }
}
