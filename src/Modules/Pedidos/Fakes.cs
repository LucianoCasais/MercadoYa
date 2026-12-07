namespace MercadoYa.Modules.Pedidos;

/// FAKE: reserva siempre y no toca el stock real. Es el valor inicial de AddPedidosModule; la API y el worker lo reemplazan por HttpStockClient.
public sealed class FakeStockClient : IStockClient
{
    public Task<StockReserveOutcome> ReserveAsync(Guid orderId, IReadOnlyList<OrderLineRequest> items, CancellationToken ct) =>
        Task.FromResult(StockReserveOutcome.Reserved);

    public Task ReleaseAsync(Guid orderId, CancellationToken ct) => Task.CompletedTask;
}

/// FAKE: misma regla de simulacion que el servicio Payments (importes que terminan en 999 centavos se rechazan).
/// Lo usan los tests; en la API y el worker lo reemplaza el cliente gRPC real.
public sealed class FakePaymentGateway : IPaymentGateway
{
    public Task<PaymentResult> ChargeAsync(Guid orderId, long amountCents, CancellationToken ct) =>
        Task.FromResult(amountCents % 1000 == 999
            ? new PaymentResult(PaymentOutcome.Rejected, "ImporteRechazado")
            : new PaymentResult(PaymentOutcome.Approved));
}

/// FAKE de la devolucion: devuelve todo lo que el fake de cobro aprobo (el resto no se cobro). Los hosts reales lo reemplazan
/// con AddGrpcPaymentGateway; los tests de la API lo usan para no depender de Payments.
public sealed class FakePaymentRefunds : IPaymentRefunds
{
    public Task<RefundOutcome> RefundAsync(Guid orderId, long amountCents, CancellationToken ct) =>
        Task.FromResult(amountCents % 1000 == 999 ? RefundOutcome.NothingCharged : RefundOutcome.Refunded);
}
