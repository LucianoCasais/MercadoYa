using System.Text.Json;
using MercadoYa.Shared;
using Microsoft.Extensions.Logging;

namespace MercadoYa.Modules.Pedidos;

/// Que hacer con el mensaje de RabbitMQ despues de procesarlo.
///  Ack        -> terminado (con exito, o ya estaba hecho): se confirma y sale de la cola.
///  Requeue    -> fallo transitorio (BD caida, no se pudo compensar): se devuelve a la cola. La cola `orders` es quorum con
///                x-delivery-limit 5: pasadas 5 entregas RabbitMQ lo manda solo al DLX `orders.dlx` -> cola `orders.dead`.
///  DeadLetter -> mensaje que nunca se va a poder procesar (JSON roto, pedido inexistente): directo a `orders.dead`, sin reintentos.
public enum MessageDisposition { Ack, Requeue, DeadLetter }

/// Puerto de persistencia que usa la SAGA (lo implementa EfOrderRepository).
public interface ISagaOrderStore
{
    /// Pedido con sus items (sin tracking); null si no existe.
    Task<Order?> FindForSagaAsync(Guid orderId, CancellationToken ct);

    /// Cambia el estado SOLO si el pedido sigue Pendiente (UPDATE ... WHERE Status = 'Pendiente'). Devuelve false si otro
    /// proceso ya lo habia finalizado. Es lo que hace segura la SAGA ante mensajes duplicados o dos workers a la vez.
    Task<bool> TryFinalizeAsync(Guid orderId, OrderStatus to, RejectionReason? reason, CancellationToken ct);
}

/// SAGA del checkout (orquestada por el worker). Se ejecuta una vez por mensaje OrderRequested:
///   1. Lee el pedido de la BD (los items y el total NO se toman del mensaje: la BD es la fuente de verdad).
///      - ya Confirmado -> mensaje duplicado: se vuelve a confirmar la reserva de stock (idempotente), por si la anterior fallo, y ack.
///      - ya Entregado/Cancelado -> mensaje duplicado, ack.
///      - ya Rechazado -> reentrega: se repite la compensacion (liberar stock y, si venció, devolver el cobro; los dos idempotentes)
///        por si la anterior fallo, y ack.
///      - Pendiente hace mas de PendingOrderPolicy.ExpireAfter (15 min) -> vence: Rechazado (Vencido) y compensa.
///   2. Reserva stock (idempotente por pedido): sin stock -> Rechazado(SinStock); error -> Rechazado(StockNoDisponible).
///   3. Cobra (Payments, idempotente por pedido): Aprobado -> Confirmado y despues la reserva de stock pasa a Confirmada (venta
///      concretada: desde ahi la compensacion no puede devolver ese stock, solo la cancelacion del admin); Rechazado -> libera stock
///      + Rechazado(PagoFallido); caido o lento -> libera stock + Rechazado(PagoNoDisponible).
/// La reserva se confirma DESPUES de confirmar el pedido, no antes: un pedido que otro worker venza mientras se cobra nunca queda
/// con una reserva Confirmada que la compensacion no pueda devolver. Si la confirmacion falla se pide reintentar: el mensaje vuelve,
/// ve el pedido Confirmado y repite solo la confirmacion de la reserva.
/// Al rechazar se finaliza el pedido PRIMERO y despues se libera el stock: si el worker muere o la liberacion falla, el mensaje se
/// reentrega, ve el pedido Rechazado y repite la liberacion. Nunca se reserva de nuevo un pedido ya rechazado.
/// Los cambios de estado son condicionales (solo desde Pendiente): de dos workers que procesen el mismo pedido, gana uno.
/// Quien PIERDE esa carrera contra un rechazo (por ejemplo el vencimiento) libera el stock que haya reservado: si no, la reserva
/// quedaria colgada de un pedido ya rechazado. Si la perdio contra una confirmacion no libera nada.
public sealed class OrderSagaProcessor(ISagaOrderStore orders, IStockClient stock, IPaymentGateway payments, IPaymentRefunds refunds,
    ILogger<OrderSagaProcessor> logger, PendingOrderPolicy? policy = null, TimeProvider? clock = null)
{
    private readonly PendingOrderPolicy _policy = policy ?? PendingOrderPolicy.Default;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<MessageDisposition> HandleAsync(ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        OrderRequested? message;
        try { message = OrderMessages.Parse(body.Span); }
        catch (JsonException ex)
        {
            logger.LogError(ex, "Mensaje OrderRequested ilegible; va a la cola de mensajes muertos");
            return MessageDisposition.DeadLetter;
        }
        if (message is null || message.OrderId == Guid.Empty)
        {
            logger.LogError("Mensaje OrderRequested sin OrderId; va a la cola de mensajes muertos");
            return MessageDisposition.DeadLetter;
        }

        try { return await ProcessAsync(message.OrderId, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Error procesando el pedido {OrderId}; se devuelve a la cola para reintentar", message.OrderId);
            return MessageDisposition.Requeue;
        }
    }

    private async Task<MessageDisposition> ProcessAsync(Guid orderId, CancellationToken ct)
    {
        var order = await orders.FindForSagaAsync(orderId, ct);
        if (order is null)
        {
            logger.LogError("El pedido {OrderId} no existe; el mensaje va a la cola de mensajes muertos", orderId);
            return MessageDisposition.DeadLetter;
        }

        switch (order.Status)
        {
            case OrderStatus.Pendiente:
                break;
            case OrderStatus.Rechazado:
                return await CompensateAsync(order.Id, order.TotalCents, order.Reason, ct);   // reentrega: asegura que el stock quedo liberado
            case OrderStatus.Confirmado:
                logger.LogInformation("El pedido {OrderId} ya esta Confirmado; mensaje duplicado, se asegura la reserva de stock", orderId);
                return await ConfirmReservationAsync(orderId, ct);   // reentrega: asegura que la reserva quedo Confirmada
            default:
                logger.LogInformation("El pedido {OrderId} ya esta {Status}; mensaje duplicado, se ignora", orderId, order.Status);
                return MessageDisposition.Ack;
        }

        if (_clock.GetUtcNow() - order.CreatedAt > _policy.ExpireAfter) return await ExpireAsync(order, ct);

        // Paso 2: reservar stock.
        var lines = order.Items.OrderBy(i => i.ProductId).Select(i => new OrderLineRequest(i.ProductId, i.Quantity)).ToList();
        var reserve = await ReserveAsync(orderId, lines, ct);
        if (reserve == StockReserveOutcome.InsufficientStock)
            return await RejectAsync(orderId, order.TotalCents, RejectionReason.SinStock, releaseStock: false, ct);   // la reserva es atomica: no quedo nada reservado
        if (reserve == StockReserveOutcome.Unavailable)
            return await RejectAsync(orderId, order.TotalCents, RejectionReason.StockNoDisponible, releaseStock: true, ct);   // por si la reserva si se aplico

        // Paso 3: cobrar.
        var payment = await ChargeAsync(orderId, order.TotalCents, ct);
        switch (payment.Outcome)
        {
            case PaymentOutcome.Approved:
                if (await orders.TryFinalizeAsync(orderId, OrderStatus.Confirmado, null, ct))
                {
                    logger.LogInformation("Pedido {OrderId} confirmado", orderId);
                    return await ConfirmReservationAsync(orderId, ct);
                }
                logger.LogInformation("El pedido {OrderId} ya lo habia finalizado otro proceso", orderId);
                return await ReleaseIfRejectedAsync(orderId, order.TotalCents, charged: true, ct);   // si lo rechazaron mientras se cobraba, sobran la reserva y el cobro de este worker
            case PaymentOutcome.Rejected:
                return await RejectAsync(orderId, order.TotalCents, RejectionReason.PagoFallido, releaseStock: true, ct);
            default:
                return await RejectAsync(orderId, order.TotalCents, RejectionReason.PagoNoDisponible, releaseStock: true, ct);
        }
    }

    /// Finaliza el pedido como Rechazado y despues compensa. Quien consigue finalizarlo compensa sin mirar nada mas. Quien pierde
    /// la carrera solo libera si el ganador tambien lo rechazo (ReleaseIfRejectedAsync): si lo confirmo, liberar seria un error.
    private async Task<MessageDisposition> RejectAsync(Guid orderId, long totalCents, RejectionReason reason, bool releaseStock, CancellationToken ct)
    {
        if (!await orders.TryFinalizeAsync(orderId, OrderStatus.Rechazado, reason, ct))
        {
            logger.LogInformation("El pedido {OrderId} ya lo habia finalizado otro proceso", orderId);
            return releaseStock ? await ReleaseIfRejectedAsync(orderId, totalCents, charged: false, ct) : MessageDisposition.Ack;
        }
        logger.LogInformation("Pedido {OrderId} rechazado: {Reason}", orderId, reason);
        return releaseStock ? await CompensateAsync(orderId, totalCents, reason, ct) : MessageDisposition.Ack;
    }

    /// El pedido estuvo Pendiente mas de ExpireAfter: se lo rechaza como Vencido y despues se compensa. Si otro proceso lo finalizo
    /// antes (lo confirmo o lo rechazo), no se hace nada mas.
    private async Task<MessageDisposition> ExpireAsync(Order order, CancellationToken ct)
    {
        if (!await orders.TryFinalizeAsync(order.Id, OrderStatus.Rechazado, RejectionReason.Vencido, ct))
        {
            logger.LogInformation("El pedido {OrderId} ya lo habia finalizado otro proceso", order.Id);
            return MessageDisposition.Ack;
        }
        logger.LogWarning("Pedido {OrderId} vencido: estuvo Pendiente mas de {Minutes} min sin procesarse", order.Id, _policy.ExpireAfter.TotalMinutes);
        return await CompensateAsync(order.Id, order.TotalCents, RejectionReason.Vencido, ct);
    }

    /// Compensa un pedido Rechazado (reentrega o recien rechazado): solo hay algo que deshacer si el rechazo ocurrio despues de reservar.
    ///  - Vencido: puede haber un worker atrasado cobrandolo. Primero la plata y despues el stock, como en la cancelacion del admin.
    ///  - PagoNoDisponible: el cobro pudo aplicarse aunque la respuesta no llego. Primero se libera el stock (no depende de Pagos y no
    ///    debe quedar trabado mientras Pagos esta caido) y despues se devuelve el cobro, si lo hubo.
    ///  - StockNoDisponible y PagoFallido: no hubo cobro, alcanza con liberar.
    /// Si Pagos no responde se pide reintentar (el mensaje vuelve a la cola; todos los pasos son idempotentes).
    private async Task<MessageDisposition> CompensateAsync(Guid orderId, long totalCents, RejectionReason? reason, CancellationToken ct)
    {
        switch (reason)
        {
            case RejectionReason.Vencido:
                if (!await RefundAsync(orderId, totalCents, ct)) return MessageDisposition.Requeue;
                return await ReleaseAsync(orderId, ct);
            case RejectionReason.PagoNoDisponible:
            {
                var released = await ReleaseAsync(orderId, ct);
                if (released != MessageDisposition.Ack) return released;
                return await RefundAsync(orderId, totalCents, ct) ? MessageDisposition.Ack : MessageDisposition.Requeue;
            }
            case RejectionReason.StockNoDisponible or RejectionReason.PagoFallido:
                return await ReleaseAsync(orderId, ct);
            default:
                return MessageDisposition.Ack;
        }
    }

    /// Devuelve el cobro del pedido (idempotente). Que no haya nada cobrado cuenta como hecho. False si Pagos no responde.
    private async Task<bool> RefundAsync(Guid orderId, long totalCents, CancellationToken ct)
    {
        var outcome = RefundOutcome.Unavailable;
        try { outcome = await refunds.RefundAsync(orderId, totalCents, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { logger.LogError(ex, "Fallo la devolucion del cobro del pedido {OrderId}", orderId); }
        if (outcome != RefundOutcome.Unavailable) return true;
        logger.LogError("No se pudo devolver el cobro del pedido {OrderId}; se reintenta", orderId);
        return false;
    }

    /// Este worker perdio la carrera por finalizar el pedido: si el ganador lo dejo Rechazado (por ejemplo Vencido) la reserva que
    /// este worker hizo no la libera nadie mas, asi que la libera aca (idempotente). Si este worker ya habia cobrado (charged) tambien
    /// devuelve el cobro: es la plata que de otro modo quedaria cobrada en un pedido rechazado. Si el pedido quedo Confirmado, no se toca.
    private async Task<MessageDisposition> ReleaseIfRejectedAsync(Guid orderId, long totalCents, bool charged, CancellationToken ct)
    {
        var current = await orders.FindForSagaAsync(orderId, ct);
        if (current?.Status != OrderStatus.Rechazado) return MessageDisposition.Ack;
        if (!charged) return await ReleaseAsync(orderId, ct);

        var released = await ReleaseAsync(orderId, ct);
        if (released != MessageDisposition.Ack) return released;
        return await RefundAsync(orderId, totalCents, ct) ? MessageDisposition.Ack : MessageDisposition.Requeue;
    }

    /// El pedido ya esta Confirmado: su reserva de stock pasa de Reservada a Confirmada (idempotente). Si Inventario no responde se
    /// pide reintentar; el pedido ya quedo bien (el stock esta descontado y el admin puede cancelarlo igual), solo falta la marca.
    /// Que la reserva no exista o ya este liberada no tiene arreglo reintentando: se registra el error y se confirma el mensaje.
    private async Task<MessageDisposition> ConfirmReservationAsync(Guid orderId, CancellationToken ct)
    {
        try
        {
            var outcome = await stock.ConfirmAsync(orderId, ct);
            if (outcome != StockConfirmOutcome.Confirmed)
                logger.LogError("El pedido {OrderId} esta Confirmado pero su reserva de stock no se pudo confirmar: {Outcome}", orderId, outcome);
            return MessageDisposition.Ack;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "No se pudo confirmar la reserva de stock del pedido {OrderId}; se reintenta", orderId);
            return MessageDisposition.Requeue;
        }
    }

    private async Task<MessageDisposition> ReleaseAsync(Guid orderId, CancellationToken ct)
    {
        try
        {
            await stock.ReleaseAsync(orderId, ct);
            return MessageDisposition.Ack;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Compensacion fallida: no se confirma el mensaje. Se reintenta hasta x-delivery-limit y despues va a orders.dead.
            logger.LogError(ex, "No se pudo liberar el stock del pedido {OrderId}; se reintenta", orderId);
            return MessageDisposition.Requeue;
        }
    }

    private async Task<StockReserveOutcome> ReserveAsync(Guid orderId, IReadOnlyList<OrderLineRequest> lines, CancellationToken ct)
    {
        try { return await stock.ReserveAsync(orderId, lines, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)   // incluye el timeout del HttpClient (TaskCanceledException)
        {
            logger.LogError(ex, "Fallo la reserva de stock del pedido {OrderId}", orderId);
            return StockReserveOutcome.Unavailable;
        }
    }

    private async Task<PaymentResult> ChargeAsync(Guid orderId, long amountCents, CancellationToken ct)
    {
        try { return await payments.ChargeAsync(orderId, amountCents, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Fallo el cobro del pedido {OrderId}", orderId);
            return new PaymentResult(PaymentOutcome.Unavailable, "Servicio de pagos no disponible");
        }
    }
}
