using Microsoft.Extensions.Logging;
using Polly;

namespace MercadoYa.Modules.Pedidos;

/// Resultado de devolver el cobro de un pedido.
/// - Refunded: la plata se devolvio (en esta llamada o en una anterior).
/// - NothingCharged: no habia un cobro aprobado (rechazado o todavia sin cobrar). Si no habia ningun cobro, Payments deja el
///   pedido anulado y un cobro posterior del mismo pedido se rechaza: no puede colarse un cobro despues de cancelar o vencer.
/// - Unavailable: Payments no respondio (tras los reintentos). La devolucion es idempotente: se puede volver a pedir.
public enum RefundOutcome { Refunded, NothingCharged, Unavailable }

/// Puerto de devoluciones (Payments.RefundOrder en contracts/payments.proto). Separado de IPaymentGateway porque lo usan
/// otros (la cancelacion del admin y el vencimiento de pedidos), no la SAGA de compra. Idempotente por pedido: repetirlo
/// nunca devuelve dos veces. amountCents es el total del pedido, el mismo que se cobro.
public interface IPaymentRefunds
{
    Task<RefundOutcome> RefundAsync(Guid orderId, long amountCents, CancellationToken ct);
}

/// Decorador de las devoluciones con el MISMO pipeline Polly que los cobros: un solo circuit breaker por servicio de pagos.
/// "No disponible" (devuelto o lanzado), timeouts y caidas se reintentan. Si se agotan los reintentos, el circuito esta abierto
/// o Payments responde un error que no se arregla reintentando (ver GrpcPaymentGateway), devuelve Unavailable: quien llama
/// no da por cancelado el pedido y pide reintentar.
public sealed class ResilientPaymentRefunds(IPaymentRefunds inner, ResiliencePipeline pipeline, ILogger? logger = null) : IPaymentRefunds
{
    public async Task<RefundOutcome> RefundAsync(Guid orderId, long amountCents, CancellationToken ct)
    {
        try
        {
            return await pipeline.ExecuteAsync(async token =>
            {
                var outcome = await inner.RefundAsync(orderId, amountCents, token);
                if (outcome == RefundOutcome.Unavailable) throw new TransientPaymentFault("Servicio de pagos no disponible");
                return outcome;
            }, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Devolucion del pedido {OrderId} no disponible tras los reintentos ({Error})", orderId, ex.GetType().Name);
            return RefundOutcome.Unavailable;
        }
    }
}
