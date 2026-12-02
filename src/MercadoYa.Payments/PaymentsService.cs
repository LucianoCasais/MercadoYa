using Grpc.Core;
using MercadoYa.Payments.Grpc;
using MercadoYa.Shared;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace MercadoYa.Payments;

/// Adaptador gRPC de contracts/payments.proto. Solo traduce: valida la request, llama a PaymentProcessor y convierte
/// cada situacion en un codigo gRPC que quien llama pueda distinguir (reintentar o no). Igual para el cobro y la devolucion:
/// - InvalidArgument: order_id no es un GUID o amount_cents no es positivo (no tiene sentido reintentar).
/// - FailedPrecondition: el pedido ya tiene un cobro por otro importe (no reintentar).
/// - Unavailable: la base de pagos no responde (transitorio: Polly puede reintentar).
/// - Unauthenticated / PermissionDenied: sin token valido / token que no es del client orders-worker.
[Authorize(Policy = Policies.Worker)]
public sealed class PaymentsService(PaymentProcessor processor, ILogger<PaymentsService> logger) : Grpc.Payments.PaymentsBase
{
    public override Task<ChargeOrderReply> ChargeOrder(ChargeOrderRequest request, ServerCallContext context) =>
        RunAsync(request.OrderId, request.AmountCents, "cobrar", context, async (orderId, cents, ct) =>
        {
            var r = await processor.ChargeAsync(orderId, cents, ct);
            return new ChargeOrderReply { Status = r.Approved ? PaymentStatus.Aprobado : PaymentStatus.Rechazado, Reason = r.Reason ?? "" };
        });

    public override Task<RefundOrderReply> RefundOrder(RefundOrderRequest request, ServerCallContext context) =>
        RunAsync(request.OrderId, request.AmountCents, "devolver", context, async (orderId, cents, ct) =>
        {
            var r = await processor.RefundAsync(orderId, cents, ct);
            return new RefundOrderReply { Status = r.Refunded ? RefundStatus.Reembolsado : RefundStatus.SinCobro };
        });

    /// Validacion y traduccion de errores comunes a las dos operaciones.
    private async Task<T> RunAsync<T>(string rawOrderId, long amountCents, string action, ServerCallContext context,
        Func<Guid, long, CancellationToken, Task<T>> operation)
    {
        if (!Guid.TryParse(rawOrderId, out var orderId) || orderId == Guid.Empty)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "order_id debe ser un GUID valido."));
        if (amountCents <= 0)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "amount_cents debe ser mayor a 0."));

        try
        {
            return await operation(orderId, amountCents, context.CancellationToken);
        }
        catch (PaymentConflictException ex)
        {
            logger.LogWarning("No se pudo {Action} por importe distinto: {Message}", action, ex.Message);
            throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
        }
        catch (Exception ex) when (IsDatabaseUnavailable(ex) && !context.CancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Base de pagos no disponible al {Action} el pedido {OrderId}", action, orderId);
            throw new RpcException(new Status(StatusCode.Unavailable, "La base de pagos no esta disponible. Reintentar."));
        }
    }

    /// Falla de conexion o timeout con PostgreSQL (directa o envuelta por EF Core). Un error de datos no cuenta.
    private static bool IsDatabaseUnavailable(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is NpgsqlException { IsTransient: true } or TimeoutException) return true;
        return false;
    }
}
