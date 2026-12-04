using System.Text;
using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MercadoYa.Tests;

/// Dia 9: SAGA del worker (reservar stock, cobrar, confirmar o compensar), idempotencia y mensajes a la DLQ. Sin RabbitMQ ni BD:
/// el consumidor solo traduce MessageDisposition a ack / nack, la logica esta en OrderSagaProcessor.
public class OrderSagaProcessorTests
{
    // ---- dobles de prueba ----
    private sealed class InMemoryStore : ISagaOrderStore
    {
        public Dictionary<Guid, Order> Orders { get; } = [];
        public bool FailFind { get; set; }
        public int FinalizeCalls { get; private set; }

        public Task<Order?> FindForSagaAsync(Guid orderId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (FailFind) throw new InvalidOperationException("BD caida");
            return Task.FromResult(Orders.GetValueOrDefault(orderId));
        }

        // Misma regla que el UPDATE ... WHERE Status = 'Pendiente' de EfOrderRepository.
        public Task<bool> TryFinalizeAsync(Guid orderId, OrderStatus to, RejectionReason? reason, CancellationToken ct)
        {
            FinalizeCalls++;
            return Task.FromResult(Orders.TryGetValue(orderId, out var o) && o.TryTransition(to, reason, OrderActor.Saga));
        }
    }

    private sealed class ScriptedStock : IStockClient
    {
        public StockReserveOutcome Reserve { get; set; } = StockReserveOutcome.Reserved;
        public bool ReserveThrows { get; set; }
        public bool ReleaseThrows { get; set; }
        public StockConfirmOutcome ConfirmOutcome { get; set; } = StockConfirmOutcome.Confirmed;
        public bool ConfirmThrows { get; set; }
        /// Se ejecuta al confirmar la reserva (antes de responder): deja ver en que estado estaba el pedido en ese momento.
        public Action<Guid>? OnConfirm { get; set; }
        public List<Guid> Reserved { get; } = [];
        public List<Guid> Released { get; } = [];
        public List<Guid> Confirmed { get; } = [];
        public IReadOnlyList<OrderLineRequest>? LastItems { get; private set; }

        public Task<StockReserveOutcome> ReserveAsync(Guid orderId, IReadOnlyList<OrderLineRequest> items, CancellationToken ct)
        {
            if (ReserveThrows) throw new HttpRequestException("stock caido");
            Reserved.Add(orderId); LastItems = items;
            return Task.FromResult(Reserve);
        }

        public Task ReleaseAsync(Guid orderId, CancellationToken ct)
        {
            if (ReleaseThrows) throw new HttpRequestException("stock caido");
            Released.Add(orderId);
            return Task.CompletedTask;
        }

        public Task<StockConfirmOutcome> ConfirmAsync(Guid orderId, CancellationToken ct)
        {
            if (ConfirmThrows) throw new HttpRequestException("stock caido");
            OnConfirm?.Invoke(orderId);
            Confirmed.Add(orderId);
            return Task.FromResult(ConfirmOutcome);
        }
    }

    private sealed class ScriptedPayments : IPaymentGateway
    {
        public PaymentOutcome Outcome { get; set; } = PaymentOutcome.Approved;
        public bool Throws { get; set; }
        public List<(Guid OrderId, long Amount)> Charges { get; } = [];

        public Task<PaymentResult> ChargeAsync(Guid orderId, long amountCents, CancellationToken ct)
        {
            if (Throws) throw new InvalidOperationException("payments caido");
            Charges.Add((orderId, amountCents));
            return Task.FromResult(new PaymentResult(Outcome));
        }
    }

    private sealed class ScriptedRefunds : IPaymentRefunds
    {
        public RefundOutcome Outcome { get; set; } = RefundOutcome.Refunded;
        public bool Throws { get; set; }
        public List<(Guid OrderId, long Amount)> Refunds { get; } = [];

        public Task<RefundOutcome> RefundAsync(Guid orderId, long amountCents, CancellationToken ct)
        {
            if (Throws) throw new InvalidOperationException("payments caido");
            Refunds.Add((orderId, amountCents));
            return Task.FromResult(Outcome);
        }
    }

    /// Reloj fijo para probar el vencimiento sin esperar 15 minutos.
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static Order NewOrder(InMemoryStore store, long unitPrice = 480000, int qty = 2)
    {
        var o = new Order { UserId = "u1", IdempotencyKey = Guid.NewGuid().ToString() };
        o.Items.Add(new OrderItem { OrderId = o.Id, ProductId = 1, ProductName = "Yerba", UnitPriceCents = unitPrice, Quantity = qty });
        o.TotalCents = unitPrice * qty;
        store.Orders[o.Id] = o;
        return o;
    }

    private static byte[] Message(Order o) => OrderMessages.ToBytes(o.ToRequestedMessage());

    private static (OrderSagaProcessor Saga, InMemoryStore Store, ScriptedStock Stock, ScriptedPayments Pay) Build() =>
        Build(new InMemoryStore(), new ScriptedStock(), new ScriptedPayments());

    private static (OrderSagaProcessor, InMemoryStore, ScriptedStock, ScriptedPayments) Build(InMemoryStore s, ScriptedStock st, ScriptedPayments p) =>
        (new OrderSagaProcessor(s, st, p, new ScriptedRefunds(), NullLogger<OrderSagaProcessor>.Instance), s, st, p);

    // ---- camino feliz ----

    [Fact]
    public async Task Reserva_cobra_y_confirma()
    {
        var (saga, store, stock, pay) = Build();
        var order = NewOrder(store);

        var result = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Ack, result);
        Assert.Equal(OrderStatus.Confirmado, order.Status);
        Assert.Null(order.Reason);
        Assert.Single(stock.Reserved);
        Assert.Empty(stock.Released);
        Assert.Single(pay.Charges);
    }

    [Fact]
    public async Task Usa_los_items_y_el_total_de_la_BD_no_los_del_mensaje()
    {
        var (saga, store, stock, pay) = Build();
        var order = NewOrder(store, unitPrice: 100000, qty: 3);
        // Mensaje manipulado: otro producto, otra cantidad y un total de 1 centavo.
        var tampered = new OrderRequested(order.Id, "u1", [new OrderItemMessage(99, 50)], 1);

        await saga.HandleAsync(OrderMessages.ToBytes(tampered), CancellationToken.None);

        Assert.Single(stock.LastItems!);
        Assert.Equal(1, stock.LastItems![0].ProductId);
        Assert.Equal(3, stock.LastItems![0].Quantity);
        Assert.Equal(300000L, pay.Charges[0].Amount);
    }

    // ---- compensaciones ----

    [Fact]
    public async Task Sin_stock_rechaza_sin_cobrar_ni_liberar()
    {
        var (saga, store, stock, pay) = Build();
        stock.Reserve = StockReserveOutcome.InsufficientStock;
        var order = NewOrder(store);

        var result = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Ack, result);
        Assert.Equal(OrderStatus.Rechazado, order.Status);
        Assert.Equal(RejectionReason.SinStock, order.Reason);
        Assert.Empty(pay.Charges);
        Assert.Empty(stock.Released);
    }

    [Fact]
    public async Task Stock_caido_rechaza_y_libera_por_si_la_reserva_se_aplico()
    {
        var (saga, store, stock, pay) = Build();
        stock.ReserveThrows = true;
        var order = NewOrder(store);

        var result = await saga.HandleAsync(Message(order), CancellationToken.None);

        // La reserva fallo (quiza se aplico): se rechaza y se intenta liberar; la liberacion si responde, asi que hay ack.
        Assert.Equal(OrderStatus.Rechazado, order.Status);
        Assert.Equal(RejectionReason.StockNoDisponible, order.Reason);
        Assert.Equal(MessageDisposition.Ack, result);
        Assert.Single(stock.Released);
        Assert.Empty(pay.Charges);
    }

    [Fact]
    public async Task Pago_rechazado_libera_el_stock_y_rechaza()
    {
        var (saga, store, stock, pay) = Build();
        pay.Outcome = PaymentOutcome.Rejected;
        var order = NewOrder(store);

        var result = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Ack, result);
        Assert.Equal(OrderStatus.Rechazado, order.Status);
        Assert.Equal(RejectionReason.PagoFallido, order.Reason);
        Assert.Equal(new[] { order.Id }, stock.Released.ToArray());
    }

    [Fact]
    public async Task Payments_caido_libera_el_stock_y_rechaza_por_pago_no_disponible()
    {
        var (saga, store, stock, pay) = Build();
        pay.Throws = true;
        var order = NewOrder(store);

        var result = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Ack, result);
        Assert.Equal(OrderStatus.Rechazado, order.Status);
        Assert.Equal(RejectionReason.PagoNoDisponible, order.Reason);
        Assert.Single(stock.Released);
    }

    [Fact]
    public async Task Si_falla_la_compensacion_no_se_hace_ack_y_se_reintenta()
    {
        var (saga, store, stock, pay) = Build();
        pay.Outcome = PaymentOutcome.Rejected;
        stock.ReleaseThrows = true;
        var order = NewOrder(store);

        var first = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Requeue, first);
        Assert.Equal(OrderStatus.Rechazado, order.Status);   // el pedido ya quedo finalizado...
        Assert.Empty(stock.Released);                         // ...pero el stock sigue reservado

        // RabbitMQ reentrega el mensaje, el stock ya responde: se completa la compensacion, sin reservar ni cobrar de nuevo.
        stock.ReleaseThrows = false;
        var second = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Ack, second);
        Assert.Equal(new[] { order.Id }, stock.Released.ToArray());
        Assert.Single(stock.Reserved);
        Assert.Single(pay.Charges);
        Assert.Equal(RejectionReason.PagoFallido, order.Reason);
    }

    [Fact]
    public async Task Reentrega_de_un_rechazo_por_SinStock_no_toca_el_stock()
    {
        var (saga, store, stock, _) = Build();
        stock.Reserve = StockReserveOutcome.InsufficientStock;
        var order = NewOrder(store);
        await saga.HandleAsync(Message(order), CancellationToken.None);

        var again = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Ack, again);
        Assert.Single(stock.Reserved);
        Assert.Empty(stock.Released);
    }

    // ---- idempotencia ----

    [Fact]
    public async Task Mensaje_duplicado_de_un_pedido_confirmado_no_reserva_ni_cobra_de_nuevo()
    {
        var (saga, store, stock, pay) = Build();
        var order = NewOrder(store);
        await saga.HandleAsync(Message(order), CancellationToken.None);

        var again = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Ack, again);
        Assert.Equal(OrderStatus.Confirmado, order.Status);
        Assert.Single(stock.Reserved);
        Assert.Single(pay.Charges);
        Assert.Empty(stock.Released);
    }

    [Theory]
    [InlineData(OrderStatus.Entregado)]
    [InlineData(OrderStatus.Cancelado)]
    public async Task Pedidos_ya_entregados_o_cancelados_se_ignoran(OrderStatus status)
    {
        var (saga, store, stock, pay) = Build();
        var order = NewOrder(store);
        order.TryTransition(OrderStatus.Confirmado);
        order.TryTransition(status);

        var result = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Ack, result);
        Assert.Equal(status, order.Status);
        Assert.Empty(stock.Reserved);
        Assert.Empty(pay.Charges);
        Assert.Empty(stock.Released);
        Assert.Empty(stock.Confirmed);
    }

    // ---- reserva Confirmada (B2) ----

    [Fact]
    public async Task Despues_de_confirmar_el_pedido_confirma_la_reserva_de_stock()
    {
        var (saga, store, stock, _) = Build();
        var order = NewOrder(store);
        OrderStatus? statusWhenConfirming = null;
        stock.OnConfirm = _ => statusWhenConfirming = order.Status;

        var result = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Ack, result);
        Assert.Equal(new[] { order.Id }, stock.Confirmed.ToArray());
        Assert.Equal(OrderStatus.Confirmado, statusWhenConfirming);   // primero el pedido, despues la reserva
        Assert.Empty(stock.Released);
    }

    [Fact]
    public async Task Si_Inventario_no_responde_al_confirmar_la_reserva_se_reintenta_y_el_reintento_solo_repite_esa_confirmacion()
    {
        var (saga, store, stock, pay) = Build();
        var order = NewOrder(store);
        stock.ConfirmThrows = true;

        var first = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Requeue, first);
        Assert.Equal(OrderStatus.Confirmado, order.Status);   // el pedido ya quedo bien: no se rechaza ni se libera nada
        Assert.Empty(stock.Released);
        Assert.Empty(stock.Confirmed);

        stock.ConfirmThrows = false;
        var second = await saga.HandleAsync(Message(order), CancellationToken.None);   // reentrega del mensaje

        Assert.Equal(MessageDisposition.Ack, second);
        Assert.Equal(new[] { order.Id }, stock.Confirmed.ToArray());
        Assert.Single(stock.Reserved);   // no se reserva ni se cobra de nuevo
        Assert.Single(pay.Charges);
    }

    [Fact]
    public async Task Un_mensaje_duplicado_de_un_pedido_Confirmado_vuelve_a_confirmar_la_reserva_que_es_idempotente()
    {
        var (saga, store, stock, _) = Build();
        var order = NewOrder(store);
        await saga.HandleAsync(Message(order), CancellationToken.None);

        var again = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Ack, again);
        Assert.Equal(2, stock.Confirmed.Count);
    }

    [Theory]
    [InlineData(StockConfirmOutcome.NotReserved)]
    [InlineData(StockConfirmOutcome.Released)]
    public async Task Si_la_reserva_no_existe_o_ya_se_libero_no_se_deshace_el_pedido_ni_se_reintenta_en_vano(StockConfirmOutcome outcome)
    {
        var (saga, store, stock, _) = Build();
        stock.ConfirmOutcome = outcome;
        var order = NewOrder(store);

        var result = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Ack, result);   // reintentar no lo arregla: queda el error en el log
        Assert.Equal(OrderStatus.Confirmado, order.Status);
        Assert.Empty(stock.Released);
    }

    [Theory]
    [InlineData(PaymentOutcome.Rejected)]
    [InlineData(PaymentOutcome.Unavailable)]
    public async Task Un_pedido_rechazado_no_confirma_la_reserva(PaymentOutcome outcome)
    {
        var (saga, store, stock, pay) = Build();
        pay.Outcome = outcome;
        var order = NewOrder(store);

        await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(OrderStatus.Rechazado, order.Status);
        Assert.Empty(stock.Confirmed);
        Assert.Single(stock.Released);
    }

    [Fact]
    public async Task Sin_stock_no_confirma_ninguna_reserva()
    {
        var (saga, store, stock, _) = Build();
        stock.Reserve = StockReserveOutcome.InsufficientStock;
        var order = NewOrder(store);

        await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Empty(stock.Confirmed);
    }

    [Fact]
    public async Task Los_cambios_de_estado_de_la_SAGA_quedan_en_el_historial_a_nombre_de_la_SAGA()
    {
        var (saga, store, _, _) = Build();
        var order = NewOrder(store);

        await saga.HandleAsync(Message(order), CancellationToken.None);

        var change = Assert.Single(order.History);
        Assert.Equal(OrderStatus.Pendiente, change.FromStatus);
        Assert.Equal(OrderStatus.Confirmado, change.ToStatus);
        Assert.Equal(OrderActorType.Sistema, change.ActorType);
        Assert.Equal("SAGA (worker)", change.ActorName);
    }

    [Fact]
    public async Task Si_otro_worker_gano_la_carrera_no_se_libera_stock_de_un_pedido_confirmado()
    {
        // Este worker lee el pedido Pendiente, pero mientras tanto otro lo confirma; despues el stock de este worker "falla".
        var store = new InMemoryStore();
        var order = NewOrder(store);
        var racing = new RacingStock(store);
        var saga = new OrderSagaProcessor(store, racing, new ScriptedPayments(), new ScriptedRefunds(), NullLogger<OrderSagaProcessor>.Instance);

        var result = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Ack, result);
        Assert.Equal(OrderStatus.Confirmado, order.Status);   // lo dejo el otro worker
        Assert.Equal(0, racing.Releases);                     // y este no compenso nada
    }

    private sealed class RacingStock(InMemoryStore store) : IStockClient
    {
        public int Releases { get; private set; }
        public Task<StockReserveOutcome> ReserveAsync(Guid orderId, IReadOnlyList<OrderLineRequest> items, CancellationToken ct)
        {
            store.Orders[orderId].TryTransition(OrderStatus.Confirmado);   // el otro worker termina antes
            throw new HttpRequestException("timeout");
        }
        public Task ReleaseAsync(Guid orderId, CancellationToken ct) { Releases++; return Task.CompletedTask; }
    }

    // ---- pedidos que vencen (B1) ----

    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private static (OrderSagaProcessor Saga, InMemoryStore Store, ScriptedStock Stock, ScriptedPayments Pay, ScriptedRefunds Refunds) BuildAt(DateTimeOffset now)
    {
        var store = new InMemoryStore(); var stock = new ScriptedStock(); var pay = new ScriptedPayments(); var refunds = new ScriptedRefunds();
        return (new OrderSagaProcessor(store, stock, pay, refunds, NullLogger<OrderSagaProcessor>.Instance, PendingOrderPolicy.Default, new FixedClock(now)),
            store, stock, pay, refunds);
    }

    private static Order OldOrder(InMemoryStore store, int minutesOld)
    {
        var o = NewOrder(store);
        o.CreatedAt = Now.AddMinutes(-minutesOld);
        return o;
    }

    [Fact]
    public async Task Un_pedido_Pendiente_de_mas_de_15_minutos_vence_sin_reservar_ni_cobrar_y_devuelve_el_cobro_y_el_stock()
    {
        var (saga, store, stock, pay, refunds) = BuildAt(Now);
        var order = OldOrder(store, minutesOld: 16);

        var result = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Ack, result);
        Assert.Equal(OrderStatus.Rechazado, order.Status);
        Assert.Equal(RejectionReason.Vencido, order.Reason);
        Assert.Empty(stock.Reserved);                          // un pedido vencido ya no se procesa
        Assert.Empty(pay.Charges);
        Assert.Equal((order.Id, order.TotalCents), Assert.Single(refunds.Refunds));   // por si un worker atrasado lo cobro (o para dejarlo Anulado)
        Assert.Equal(order.Id, Assert.Single(stock.Released));              // por si un worker atrasado reservo
    }

    [Fact]
    public async Task Un_pedido_de_14_minutos_todavia_se_procesa_normalmente()
    {
        var (saga, store, stock, pay, refunds) = BuildAt(Now);
        var order = OldOrder(store, minutesOld: 14);

        await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(OrderStatus.Confirmado, order.Status);
        Assert.Single(stock.Reserved);
        Assert.Single(pay.Charges);
        Assert.Empty(refunds.Refunds);
    }

    [Fact]
    public async Task Si_Pagos_no_responde_al_vencer_el_mensaje_vuelve_a_la_cola_sin_liberar_y_la_reentrega_termina_la_compensacion()
    {
        var (saga, store, stock, _, refunds) = BuildAt(Now);
        var order = OldOrder(store, minutesOld: 20);
        refunds.Outcome = RefundOutcome.Unavailable;

        Assert.Equal(MessageDisposition.Requeue, await saga.HandleAsync(Message(order), CancellationToken.None));
        Assert.Equal(RejectionReason.Vencido, order.Reason);   // el pedido ya quedo vencido: lo importante se decidio
        Assert.Empty(stock.Released);                          // el stock se libera despues de devolver la plata

        refunds.Outcome = RefundOutcome.Refunded;              // Pagos vuelve y RabbitMQ reentrega
        Assert.Equal(MessageDisposition.Ack, await saga.HandleAsync(Message(order), CancellationToken.None));
        Assert.Equal(order.Id, Assert.Single(stock.Released));
        Assert.Equal(2, refunds.Refunds.Count);                // idempotente: Payments responde lo mismo sin devolver dos veces
    }

    [Fact]
    public async Task Si_la_devolucion_lanza_una_excepcion_el_mensaje_vuelve_a_la_cola()
    {
        var (saga, store, stock, _, refunds) = BuildAt(Now);
        var order = OldOrder(store, minutesOld: 20);
        refunds.Throws = true;

        Assert.Equal(MessageDisposition.Requeue, await saga.HandleAsync(Message(order), CancellationToken.None));
        Assert.Empty(stock.Released);
    }

    [Fact]
    public async Task Si_el_cobro_figura_sin_cobrar_el_vencimiento_igual_libera_el_stock()
    {
        var (saga, store, stock, _, refunds) = BuildAt(Now);
        var order = OldOrder(store, minutesOld: 20);
        refunds.Outcome = RefundOutcome.NothingCharged;   // Payments dejo el pedido Anulado: un cobro atrasado se rechaza

        Assert.Equal(MessageDisposition.Ack, await saga.HandleAsync(Message(order), CancellationToken.None));
        Assert.Equal(order.Id, Assert.Single(stock.Released));
    }

    [Theory]
    [InlineData(RejectionReason.SinStock, false, false)]
    [InlineData(RejectionReason.BrokerNoDisponible, false, false)]
    [InlineData(RejectionReason.StockNoDisponible, false, true)]
    [InlineData(RejectionReason.PagoFallido, false, true)]
    [InlineData(RejectionReason.PagoNoDisponible, true, true)]   // el cobro pudo aplicarse aunque la respuesta no llego
    [InlineData(RejectionReason.Vencido, true, true)]
    public async Task La_reentrega_de_un_pedido_rechazado_compensa_solo_lo_que_hace_falta(RejectionReason reason, bool refunded, bool released)
    {
        var (saga, store, stock, _, refunds) = BuildAt(Now);
        var order = NewOrder(store);
        Assert.True(order.TryTransition(OrderStatus.Rechazado, reason));

        Assert.Equal(MessageDisposition.Ack, await saga.HandleAsync(Message(order), CancellationToken.None));
        Assert.Equal(refunded ? 1 : 0, refunds.Refunds.Count);
        Assert.Equal(released ? 1 : 0, stock.Released.Count);
    }

    /// Stock que, mientras este worker reserva, deja el pedido Vencido (otro proceso lo vence).
    private sealed class ExpiringStock(InMemoryStore store) : IStockClient
    {
        public List<Guid> Released { get; } = [];
        public Task<StockReserveOutcome> ReserveAsync(Guid orderId, IReadOnlyList<OrderLineRequest> items, CancellationToken ct)
        {
            store.Orders[orderId].TryTransition(OrderStatus.Rechazado, RejectionReason.Vencido);
            return Task.FromResult(StockReserveOutcome.Reserved);
        }
        public Task ReleaseAsync(Guid orderId, CancellationToken ct) { Released.Add(orderId); return Task.CompletedTask; }
    }

    [Theory]
    [InlineData(PaymentOutcome.Approved)]
    [InlineData(PaymentOutcome.Rejected)]
    [InlineData(PaymentOutcome.Unavailable)]
    public async Task Si_lo_vencen_mientras_este_worker_lo_procesa_este_worker_libera_el_stock_que_reservo(PaymentOutcome payment)
    {
        var store = new InMemoryStore();
        var order = NewOrder(store);
        var stock = new ExpiringStock(store);
        var refunds = new ScriptedRefunds();
        var saga = new OrderSagaProcessor(store, stock, new ScriptedPayments { Outcome = payment }, refunds, NullLogger<OrderSagaProcessor>.Instance);

        var result = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Ack, result);
        Assert.Equal(RejectionReason.Vencido, order.Reason);   // no lo pisa: sigue vencido
        Assert.Equal(order.Id, Assert.Single(stock.Released));              // sin esto la reserva quedaria colgada de un pedido rechazado
        // Si este worker llego a cobrar, ese cobro se devuelve: si no, quedaria plata cobrada en un pedido rechazado.
        Assert.Equal(payment == PaymentOutcome.Approved ? 1 : 0, refunds.Refunds.Count);
    }

    [Fact]
    public async Task Si_pierde_la_carrera_despues_de_cobrar_y_el_pedido_quedo_rechazado_se_devuelve_el_cobro_una_vez()
    {
        var store = new InMemoryStore();
        var order = NewOrder(store);
        var stock = new ExpiringStock(store); var refunds = new ScriptedRefunds();
        var saga = new OrderSagaProcessor(store, stock, new ScriptedPayments(), refunds, NullLogger<OrderSagaProcessor>.Instance);

        Assert.Equal(MessageDisposition.Ack, await saga.HandleAsync(Message(order), CancellationToken.None));

        Assert.Equal((order.Id, order.TotalCents), Assert.Single(refunds.Refunds));
        Assert.Single(stock.Released);
    }

    [Fact]
    public async Task Si_pierde_la_carrera_despues_de_cobrar_y_Pagos_no_responde_se_reintenta_con_el_stock_ya_liberado()
    {
        var store = new InMemoryStore();
        var order = NewOrder(store);
        var stock = new ExpiringStock(store); var refunds = new ScriptedRefunds { Outcome = RefundOutcome.Unavailable };
        var saga = new OrderSagaProcessor(store, stock, new ScriptedPayments(), refunds, NullLogger<OrderSagaProcessor>.Instance);

        Assert.Equal(MessageDisposition.Requeue, await saga.HandleAsync(Message(order), CancellationToken.None));
        Assert.Single(stock.Released);

        // La reentrega ve el pedido Vencido: devuelve el cobro cuando Pagos vuelve.
        refunds.Outcome = RefundOutcome.Refunded;
        Assert.Equal(MessageDisposition.Ack, await saga.HandleAsync(Message(order), CancellationToken.None));
        Assert.Equal(2, refunds.Refunds.Count);   // el primer intento fallido y el que si se hizo
    }

    [Fact]
    public async Task Si_pierde_la_carrera_despues_de_cobrar_pero_el_pedido_quedo_Confirmado_no_devuelve_nada()
    {
        var store = new InMemoryStore();
        var order = NewOrder(store);
        var refunds = new ScriptedRefunds();
        var stock = new ConfirmingStock(store);
        var saga = new OrderSagaProcessor(store, stock, new ScriptedPayments(), refunds, NullLogger<OrderSagaProcessor>.Instance);

        Assert.Equal(MessageDisposition.Ack, await saga.HandleAsync(Message(order), CancellationToken.None));

        Assert.Equal(OrderStatus.Confirmado, order.Status);
        Assert.Empty(refunds.Refunds);
        Assert.Equal(0, stock.Releases);
    }

    /// Stock que, mientras este worker reserva, deja el pedido Confirmado (otro worker termina antes).
    private sealed class ConfirmingStock(InMemoryStore store) : IStockClient
    {
        public int Releases { get; private set; }
        public Task<StockReserveOutcome> ReserveAsync(Guid orderId, IReadOnlyList<OrderLineRequest> items, CancellationToken ct)
        {
            store.Orders[orderId].TryTransition(OrderStatus.Confirmado);
            return Task.FromResult(StockReserveOutcome.Reserved);
        }
        public Task ReleaseAsync(Guid orderId, CancellationToken ct) { Releases++; return Task.CompletedTask; }
    }

    // ---- Pagos caido: el cobro pudo aplicarse sin que llegara la respuesta ----

    [Fact]
    public async Task Pagos_caido_libera_el_stock_y_pide_devolver_el_cobro_por_si_se_aplico()
    {
        var (saga, store, stock, pay, refunds) = BuildAt(Now);
        pay.Throws = true;
        var order = NewOrder(store);

        Assert.Equal(MessageDisposition.Ack, await saga.HandleAsync(Message(order), CancellationToken.None));

        Assert.Equal(RejectionReason.PagoNoDisponible, order.Reason);
        Assert.Single(stock.Released);
        Assert.Equal((order.Id, order.TotalCents), Assert.Single(refunds.Refunds));
    }

    [Fact]
    public async Task Pagos_caido_no_deja_el_stock_trabado_aunque_la_devolucion_tampoco_pueda_hacerse()
    {
        var (saga, store, stock, pay, refunds) = BuildAt(Now);
        pay.Throws = true; refunds.Outcome = RefundOutcome.Unavailable;
        var order = NewOrder(store);

        // Primero se libera el stock (no depende de Pagos) y despues se reintenta la devolucion.
        Assert.Equal(MessageDisposition.Requeue, await saga.HandleAsync(Message(order), CancellationToken.None));
        Assert.Equal(OrderStatus.Rechazado, order.Status);
        Assert.Single(stock.Released);

        refunds.Outcome = RefundOutcome.NothingCharged;   // Pagos vuelve y confirma que nunca se cobro
        Assert.Equal(MessageDisposition.Ack, await saga.HandleAsync(Message(order), CancellationToken.None));
    }

    [Fact]
    public async Task Si_otro_proceso_lo_vence_antes_este_worker_no_lo_vuelve_a_vencer_ni_compensa()
    {
        var store = new InMemoryStore();
        var stock = new ScriptedStock(); var refunds = new ScriptedRefunds();
        var order = OldOrder(store, minutesOld: 30);
        var raced = new RacedStore(store);   // el pedido lo ve Pendiente, pero cuando intenta vencerlo ya lo finalizaron

        var racing = new OrderSagaProcessor(raced, stock, new ScriptedPayments(), refunds, NullLogger<OrderSagaProcessor>.Instance, PendingOrderPolicy.Default, new FixedClock(Now));
        Assert.Equal(MessageDisposition.Ack, await racing.HandleAsync(Message(order), CancellationToken.None));
        Assert.Empty(refunds.Refunds);
        Assert.Empty(stock.Released);
    }

    /// Store cuyo TryFinalize siempre pierde la carrera (otro proceso gano).
    private sealed class RacedStore(InMemoryStore inner) : ISagaOrderStore
    {
        public Task<Order?> FindForSagaAsync(Guid orderId, CancellationToken ct) => inner.FindForSagaAsync(orderId, ct);
        public Task<bool> TryFinalizeAsync(Guid orderId, OrderStatus to, RejectionReason? reason, CancellationToken ct) => Task.FromResult(false);
    }

    // ---- politica de pedidos Pendiente ----

    [Fact]
    public void La_politica_usa_2_min_60_s_y_15_min_por_defecto_y_se_configura_en_segundos()
    {
        Assert.Equal(TimeSpan.FromMinutes(2), PendingOrderPolicy.Default.RepublishAfter);
        Assert.Equal(TimeSpan.FromSeconds(60), PendingOrderPolicy.Default.SweepInterval);
        Assert.Equal(TimeSpan.FromMinutes(15), PendingOrderPolicy.Default.ExpireAfter);

        var empty = PendingOrderPolicy.From(new ConfigurationBuilder().Build());
        Assert.Equal(PendingOrderPolicy.Default, empty);

        var custom = PendingOrderPolicy.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Orders:RepublishAfterSeconds"] = "5", ["Orders:SweepIntervalSeconds"] = "1.5", ["Orders:ExpireAfterSeconds"] = "30",
        }).Build());
        Assert.Equal(new PendingOrderPolicy(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(30)), custom);

        var invalid = PendingOrderPolicy.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Orders:RepublishAfterSeconds"] = "abc", ["Orders:ExpireAfterSeconds"] = "-3",
        }).Build());
        Assert.Equal(PendingOrderPolicy.Default, invalid);   // un valor invalido no rompe: se usa el de por defecto
    }

    // ---- fallos transitorios y mensajes invalidos (DLQ) ----

    [Fact]
    public async Task Si_la_BD_falla_se_devuelve_a_la_cola()
    {
        var (saga, store, stock, _) = Build();
        var order = NewOrder(store);
        store.FailFind = true;

        var result = await saga.HandleAsync(Message(order), CancellationToken.None);

        Assert.Equal(MessageDisposition.Requeue, result);
        Assert.Empty(stock.Reserved);
        Assert.Equal(OrderStatus.Pendiente, order.Status);
    }

    [Fact]
    public async Task Pedido_inexistente_va_directo_a_la_cola_de_mensajes_muertos()
    {
        var (saga, _, stock, _) = Build();
        var ghost = new OrderRequested(Guid.NewGuid(), "u1", [new OrderItemMessage(1, 1)], 100);

        var result = await saga.HandleAsync(OrderMessages.ToBytes(ghost), CancellationToken.None);

        Assert.Equal(MessageDisposition.DeadLetter, result);
        Assert.Empty(stock.Reserved);
    }

    [Theory]
    [InlineData("esto no es json")]
    [InlineData("{\"orderId\": \"no-es-un-guid\"}")]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task Mensajes_ilegibles_van_a_la_cola_de_mensajes_muertos(string body)
    {
        var (saga, _, stock, pay) = Build();

        var result = await saga.HandleAsync(Encoding.UTF8.GetBytes(body), CancellationToken.None);

        Assert.Equal(MessageDisposition.DeadLetter, result);
        Assert.Empty(stock.Reserved);
        Assert.Empty(pay.Charges);
    }

    [Fact]
    public async Task Si_se_apaga_el_worker_se_propaga_la_cancelacion_sin_decidir_nada()
    {
        var (saga, store, _, _) = Build();
        var order = NewOrder(store);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Ni Ack ni Requeue: el consumidor no confirma el mensaje y RabbitMQ lo reentrega al volver a arrancar.
        await Assert.ThrowsAsync<OperationCanceledException>(() => saga.HandleAsync(Message(order), cts.Token));
        Assert.Equal(OrderStatus.Pendiente, order.Status);
    }
}
