using System.Reflection;
using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MercadoYa.Tests;

public class AdminOrderServiceTests
{
    // ---- dobles de prueba (sin base de datos) ----
    private sealed class InMemoryAdminOrders(params Order[] orders) : IAdminOrderRepository
    {
        private readonly Dictionary<Guid, SemaphoreSlim> locks = orders.ToDictionary(o => o.Id, _ => new SemaphoreSlim(1, 1));
        public int Saves { get; private set; }
        /// Cuantas veces se escribio dentro de la transaccion (SaveAsync) antes de confirmar.
        public int Flushes { get; private set; }
        /// Simula que la base rechaza lo que se escribe (una restriccion que la API no previo): SaveAsync lanza.
        public bool SaveFails { get; set; }
        /// Simula que la espera del bloqueo pasa de 30 s.
        public bool LockTimesOut { get; set; }
        /// Simula que la base falla al bajar la marca de stock pendiente.
        public bool MarkFails { get; set; }
        /// Cuantas veces se bajo la marca de stock pendiente.
        public int MarkedReleased { get; private set; }

        public Task<bool> MarkStockReleasedAsync(Guid orderId, CancellationToken ct)
        {
            if (MarkFails) throw new InvalidOperationException("BD caida");
            var order = orders.FirstOrDefault(o => o.Id == orderId);
            if (order is null || !order.StockReleasePending) return Task.FromResult(false);
            order.StockReleasePending = false;
            MarkedReleased++;
            return Task.FromResult(true);
        }
        public Task<(IReadOnlyList<Order> Items, int Total)> ListAsync(OrderStatus? status, int page, int pageSize, CancellationToken ct)
        {
            var q = orders.Where(o => status is null || o.Status == status).OrderByDescending(o => o.CreatedAt).ToList();
            return Task.FromResult<(IReadOnlyList<Order>, int)>((q.Skip((page - 1) * pageSize).Take(pageSize).ToList(), q.Count));
        }
        public Task<Order?> FindAsync(Guid orderId, CancellationToken ct) => Task.FromResult(orders.FirstOrDefault(o => o.Id == orderId));
        public Task<IReadOnlyList<OrderStatusChange>?> HistoryAsync(Guid orderId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OrderStatusChange>?>(orders.FirstOrDefault(o => o.Id == orderId)?.History.ToList());

        /// Como la base: el que llega segundo espera hasta que el primero libera el pedido (commit o rollback).
        public async Task<IOrderChange?> BeginChangeAsync(Guid orderId, CancellationToken ct)
        {
            if (LockTimesOut) throw new OrderBusyException();
            var order = orders.FirstOrDefault(o => o.Id == orderId);
            if (order is null) return null;
            await locks[orderId].WaitAsync(ct);
            return new Change(this, order, locks[orderId]);
        }

        /// Una transaccion: lo que se le hace al pedido solo queda si se llega a CommitAsync; si se libera antes, el pedido vuelve a como
        /// estaba (como el rollback de la base). El doble guarda una copia del estado al abrir y la restaura.
        private sealed class Change : IOrderChange
        {
            private static readonly MethodInfo ShallowCopy = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;
            private static readonly FieldInfo[] Fields = typeof(Order).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            private readonly InMemoryAdminOrders repo;
            private readonly SemaphoreSlim gate;
            private readonly Order snapshot;
            private readonly List<OrderStatusChange> historyBefore;
            private bool released, committed;

            public Change(InMemoryAdminOrders repo, Order order, SemaphoreSlim gate)
            {
                this.repo = repo; this.gate = gate; Order = order;
                snapshot = (Order)ShallowCopy.Invoke(order, null)!;
                historyBefore = order.History.ToList();
            }

            public Order Order { get; }

            public Task SaveAsync(CancellationToken ct)
            {
                repo.Flushes++;
                if (repo.SaveFails) throw new InvalidOperationException("la base rechazo el cambio (CHECK)");
                return Task.CompletedTask;
            }

            /// Como la base: al confirmar se suelta el bloqueo de la fila (no hace falta esperar a liberar el resultado).
            public Task CommitAsync(CancellationToken ct) { committed = true; repo.Saves++; ReleaseLock(); return Task.CompletedTask; }

            public ValueTask DisposeAsync()
            {
                if (!released && !committed)
                {
                    foreach (var f in Fields) f.SetValue(Order, f.GetValue(snapshot));   // rollback del estado, la fecha y la nota
                    Order.History.Clear();
                    Order.History.AddRange(historyBefore);
                }
                ReleaseLock();
                return ValueTask.CompletedTask;
            }

            private void ReleaseLock()
            {
                if (released) return;
                released = true;
                gate.Release();
            }
        }
    }

    private sealed class ScriptedStock(bool failRelease = false, bool timeoutOnRelease = false, Task? gate = null, Action? onRelease = null) : IStockClient
    {
        public int Releases { get; private set; }
        public StockReleaseReason? LastReason { get; private set; }
        public Task<StockReserveOutcome> ReserveAsync(Guid orderId, IReadOnlyList<OrderLineRequest> items, CancellationToken ct) =>
            Task.FromResult(StockReserveOutcome.Reserved);
        public Task ReleaseAsync(Guid orderId, StockReleaseReason reason, CancellationToken ct)
        {
            LastReason = reason;
            return ReleaseAsync(orderId, ct);
        }
        public async Task ReleaseAsync(Guid orderId, CancellationToken ct)
        {
            Releases++;
            onRelease?.Invoke();
            if (gate is not null) await gate;   // deja la liberacion "en curso" para probar dos cambios a la vez
            ct.ThrowIfCancellationRequested();
            // Timeout del HttpClient (5 s): llega como TaskCanceledException aunque nadie haya cancelado la request.
            if (timeoutOnRelease) throw new TaskCanceledException("timeout", new TimeoutException());
            if (failRelease) throw new HttpRequestException("stock caido");
        }
    }

    private sealed class ScriptedRefunds(RefundOutcome outcome = RefundOutcome.Refunded, bool throws = false, Action? onCall = null, Task? gate = null) : IPaymentRefunds
    {
        public int Calls { get; private set; }
        public Guid? LastOrderId { get; private set; }
        public long LastAmount { get; private set; }
        public async Task<RefundOutcome> RefundAsync(Guid orderId, long amountCents, CancellationToken ct)
        {
            Calls++; LastOrderId = orderId; LastAmount = amountCents;
            onCall?.Invoke();
            ct.ThrowIfCancellationRequested();
            if (throws) throw new InvalidOperationException("pagos roto");
            if (gate is not null) await gate;   // deja la devolucion "en curso" para probar dos cambios a la vez
            return outcome;
        }
    }

    private static Order NewOrder(OrderStatus status = OrderStatus.Confirmado, int minutesAgo = 0)
    {
        var o = new Order
        {
            UserId = "u1", BuyerName = "Cliente Prueba", TotalCents = 1000000, IdempotencyKey = Guid.NewGuid().ToString(),
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
            Items = [new OrderItem { ProductId = 1, ProductName = "Yerba", UnitPriceCents = 500000, Quantity = 2 }],
        };
        if (status != OrderStatus.Pendiente)
        {
            Assert.True(o.TryTransition(status == OrderStatus.Rechazado ? OrderStatus.Rechazado : OrderStatus.Confirmado,
                status == OrderStatus.Rechazado ? RejectionReason.SinStock : null));
            if (status is OrderStatus.Entregado or OrderStatus.Cancelado) Assert.True(o.TryTransition(status));
        }
        return o;
    }

    private static AdminOrderService Svc(InMemoryAdminOrders repo, ScriptedStock stock, ScriptedRefunds? refunds = null) =>
        new(repo, stock, refunds ?? new ScriptedRefunds(), NullLogger<AdminOrderService>.Instance);

    // ---- cambio de estado ----
    [Fact]
    public async Task Confirmado_a_Entregado_cambia_estado_y_no_toca_el_stock()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o); var stock = new ScriptedStock();
        var r = await Svc(repo, stock).ChangeStatusAsync(o.Id, "Entregado", default);
        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
        Assert.Equal("Entregado", r.Order!.Status);
        Assert.Equal(OrderStatus.Entregado, o.Status);
        Assert.Equal(0, stock.Releases);
        Assert.Equal(1, repo.Saves);
    }

    [Fact]
    public async Task Confirmado_a_Cancelado_libera_el_stock_una_vez()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o); var stock = new ScriptedStock();
        var r = await Svc(repo, stock).ChangeStatusAsync(o.Id, "cancelado", default, note: "Motivo de prueba");   // sin distinguir mayusculas
        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
        Assert.Equal(OrderStatus.Cancelado, o.Status);
        Assert.Equal(1, stock.Releases);
        Assert.Equal(StockReleaseReason.Cancelacion, stock.LastReason);   // el historial de stock distingue la cancelacion del admin de la compensacion de la SAGA
        Assert.Equal(1, repo.Saves);
    }

    [Theory]
    [InlineData(OrderStatus.Pendiente)]
    [InlineData(OrderStatus.Rechazado)]
    [InlineData(OrderStatus.Entregado)]
    [InlineData(OrderStatus.Cancelado)]
    public async Task Solo_un_pedido_Confirmado_puede_cambiar(OrderStatus current)
    {
        var o = NewOrder(current); var repo = new InMemoryAdminOrders(o); var stock = new ScriptedStock();
        var r = await Svc(repo, stock).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");
        Assert.Equal(ChangeStatusOutcome.InvalidTransition, r.Outcome);
        Assert.Equal(current, o.Status);
        Assert.Equal(0, stock.Releases);   // cancelar dos veces no libera dos veces
        Assert.Equal(0, repo.Saves);
    }

    [Theory]
    [InlineData("Confirmado")]
    [InlineData("Pendiente")]
    [InlineData("Rechazado")]
    [InlineData("inventado")]
    [InlineData("3")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Solo_se_aceptan_Entregado_o_Cancelado(string? requested)
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o); var stock = new ScriptedStock();
        var r = await Svc(repo, stock).ChangeStatusAsync(o.Id, requested, default);
        Assert.Equal(ChangeStatusOutcome.InvalidStatus, r.Outcome);
        Assert.Equal(OrderStatus.Confirmado, o.Status);
        Assert.Equal(0, stock.Releases);
    }

    [Fact]
    public async Task Pedido_inexistente_devuelve_NotFound()
    {
        var r = await Svc(new InMemoryAdminOrders(NewOrder()), new ScriptedStock()).ChangeStatusAsync(Guid.NewGuid(), "Entregado", default);
        Assert.Equal(ChangeStatusOutcome.NotFound, r.Outcome);
    }

    [Fact]
    public async Task Si_falla_la_liberacion_despues_de_devolver_el_cobro_el_pedido_se_cancela_igual_con_el_stock_pendiente()
    {
        // El cobro ya se devolvio y eso no se deshace: dejar el pedido Confirmado permitiria entregarlo con la plata devuelta.
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o); var refunds = new ScriptedRefunds();
        var r = await Svc(repo, new ScriptedStock(failRelease: true), refunds).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");
        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
        Assert.True(r.StockReleasePending);
        Assert.Equal(OrderStatus.Cancelado, o.Status);
        Assert.True(o.StockReleasePending);
        Assert.Equal(1, refunds.Calls);
        Assert.Equal(1, repo.Saves);   // la transaccion se confirma: el estado, el historial y la marca se guardan juntos
        Assert.Equal(OrderStatus.Cancelado, o.History[^1].ToStatus);
    }

    [Fact]
    public async Task Cancelar_con_el_stock_liberado_no_deja_marca_de_stock_pendiente()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var r = await Svc(repo, new ScriptedStock()).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");
        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
        Assert.False(r.StockReleasePending);
        Assert.False(o.StockReleasePending);
    }

    [Fact]
    public async Task Si_el_stock_tarda_mas_que_el_timeout_se_trata_como_liberacion_pendiente_y_no_como_error_500()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var r = await Svc(repo, new ScriptedStock(timeoutOnRelease: true)).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");
        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
        Assert.True(r.StockReleasePending);
        Assert.Equal(OrderStatus.Cancelado, o.Status);
        Assert.Equal(1, repo.Saves);
    }

    [Fact]
    public async Task Si_el_cliente_se_desconecta_al_liberar_el_stock_la_cancelacion_igual_se_completa()
    {
        // La devolucion ya se hizo: cortar aca dejaria la plata devuelta y el pedido todavia Confirmado.
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        using var cts = new CancellationTokenSource();
        var stock = new ScriptedStock(onRelease: cts.Cancel);
        var r = await Svc(repo, stock, new ScriptedRefunds()).ChangeStatusAsync(o.Id, "Cancelado", cts.Token, note: "Motivo de prueba");

        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
        Assert.Equal(OrderStatus.Cancelado, o.Status);
        Assert.Equal(1, repo.Saves);
    }

    // ---- cancelacion con devolucion del cobro ----
    [Fact]
    public async Task Cancelar_devuelve_el_cobro_por_el_total_del_pedido_y_despues_libera_el_stock()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o); var stock = new ScriptedStock(); var refunds = new ScriptedRefunds();
        var r = await Svc(repo, stock, refunds).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");
        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
        Assert.Equal(1, refunds.Calls);
        Assert.Equal(o.Id, refunds.LastOrderId);
        Assert.Equal(o.TotalCents, refunds.LastAmount);
        Assert.Equal(1, stock.Releases);
        Assert.Equal(OrderStatus.Cancelado, o.Status);
    }

    [Fact]
    public async Task Entregar_no_devuelve_el_cobro()
    {
        var o = NewOrder(); var refunds = new ScriptedRefunds();
        var r = await Svc(new InMemoryAdminOrders(o), new ScriptedStock(), refunds).ChangeStatusAsync(o.Id, "Entregado", default);
        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
        Assert.Equal(0, refunds.Calls);
    }

    [Theory]
    [InlineData(OrderStatus.Pendiente)]
    [InlineData(OrderStatus.Rechazado)]
    [InlineData(OrderStatus.Entregado)]
    [InlineData(OrderStatus.Cancelado)]
    public async Task Un_pedido_que_no_esta_Confirmado_no_devuelve_ni_libera_nada(OrderStatus current)
    {
        var o = NewOrder(current); var stock = new ScriptedStock(); var refunds = new ScriptedRefunds();
        var r = await Svc(new InMemoryAdminOrders(o), stock, refunds).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");
        Assert.Equal(ChangeStatusOutcome.InvalidTransition, r.Outcome);
        Assert.Equal(0, refunds.Calls);
        Assert.Equal(0, stock.Releases);
    }

    [Fact]
    public async Task Si_Pagos_no_responde_el_pedido_sigue_Confirmado_sin_liberar_el_stock_y_se_puede_reintentar()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o); var stock = new ScriptedStock();
        var r = await Svc(repo, stock, new ScriptedRefunds(RefundOutcome.Unavailable)).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");
        Assert.Equal(ChangeStatusOutcome.RefundFailed, r.Outcome);
        Assert.Equal(OrderStatus.Confirmado, o.Status);
        Assert.False(o.StockReleasePending);   // nada se devolvio: no hay nada pendiente
        Assert.Equal(0, stock.Releases);   // el stock no se toca hasta que la plata este devuelta
        Assert.Equal(0, repo.Saves);

        var retry = await Svc(repo, stock, new ScriptedRefunds()).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");
        Assert.Equal(ChangeStatusOutcome.Changed, retry.Outcome);
        Assert.Equal(OrderStatus.Cancelado, o.Status);
        Assert.Equal(1, stock.Releases);
    }

    [Fact]
    public async Task Si_la_devolucion_lanza_una_excepcion_se_trata_como_Pagos_no_disponible_y_no_como_error_500()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var r = await Svc(repo, new ScriptedStock(), new ScriptedRefunds(throws: true)).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");
        Assert.Equal(ChangeStatusOutcome.RefundFailed, r.Outcome);
        Assert.Equal(OrderStatus.Confirmado, o.Status);
        Assert.Equal(0, repo.Saves);
    }

    [Fact]
    public async Task Si_falla_el_stock_despues_de_devolver_el_cobro_un_segundo_intento_es_409_y_no_devuelve_el_cobro_de_nuevo()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o); var refunds = new ScriptedRefunds();
        var first = await Svc(repo, new ScriptedStock(failRelease: true), refunds).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");
        Assert.Equal(ChangeStatusOutcome.Changed, first.Outcome);

        // El pedido ya esta Cancelado (el stock lo termina el worker): no hace falta reintentar y el panel no puede repetir la cancelacion.
        var again = await Svc(repo, new ScriptedStock(), refunds).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");
        Assert.Equal(ChangeStatusOutcome.InvalidTransition, again.Outcome);
        Assert.Equal(1, refunds.Calls);
    }

    [Fact]
    public async Task Un_pedido_cancelado_con_el_stock_pendiente_no_se_puede_marcar_como_entregado()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        await Svc(repo, new ScriptedStock(failRelease: true)).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");

        var r = await Svc(repo, new ScriptedStock()).ChangeStatusAsync(o.Id, "Entregado", default);
        Assert.Equal(ChangeStatusOutcome.InvalidTransition, r.Outcome);
        Assert.Equal(OrderStatus.Cancelado, o.Status);
    }

    [Fact]
    public async Task Si_el_cobro_figura_sin_cobrar_la_cancelacion_sigue_igual()
    {
        var o = NewOrder(); var stock = new ScriptedStock();
        var r = await Svc(new InMemoryAdminOrders(o), stock, new ScriptedRefunds(RefundOutcome.NothingCharged)).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");
        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
        Assert.Equal(1, stock.Releases);
    }

    [Fact]
    public async Task Si_el_cliente_se_desconecta_durante_la_devolucion_la_cancelacion_igual_se_completa()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        using var cts = new CancellationTokenSource();
        var stock = new ScriptedStock();
        var refunds = new ScriptedRefunds(onCall: cts.Cancel);   // el admin cierra la pestaña justo cuando se pide la devolucion
        var r = await Svc(repo, stock, refunds).ChangeStatusAsync(o.Id, "Cancelado", cts.Token, note: "Motivo de prueba");

        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
        Assert.Equal(OrderStatus.Cancelado, o.Status);
        Assert.Equal(1, refunds.Calls);
        Assert.Equal(1, stock.Releases);
        Assert.Equal(1, repo.Saves);   // commit hecho: no queda cobro devuelto con el pedido Confirmado
    }

    [Fact]
    public async Task Si_el_token_ya_esta_cancelado_al_empezar_no_se_toca_ni_el_cobro_ni_el_stock()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        var stock = new ScriptedStock(); var refunds = new ScriptedRefunds();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Svc(repo, stock, refunds).ChangeStatusAsync(o.Id, "Cancelado", cts.Token, note: "Motivo de prueba"));

        Assert.Equal(OrderStatus.Confirmado, o.Status);
        Assert.Equal(0, refunds.Calls);
        Assert.Equal(0, stock.Releases);
    }

    // ---- entrega y contacto ----
    [Fact]
    public async Task El_listado_indica_la_forma_de_entrega_y_el_detalle_trae_la_direccion_y_el_contacto()
    {
        var envio = NewOrder(); envio.SetDelivery(OrderSamples.Shipping);
        var retiro = NewOrder(); retiro.SetDelivery(OrderSamples.Pickup);
        var svc = Svc(new InMemoryAdminOrders(envio, retiro), new ScriptedStock());

        var (page, _) = await svc.ListAsync(null, 1, 20, default);
        Assert.Equal("Envio", page!.Items.Single(i => i.Id == envio.Id).DeliveryMethod);
        Assert.Equal("Retiro", page.Items.Single(i => i.Id == retiro.Id).DeliveryMethod);

        var detalle = await svc.GetAsync(envio.Id, default);
        Assert.Equal("Envio", detalle!.DeliveryMethod);
        Assert.Equal(OrderSamples.Address, detalle.DeliveryAddress);
        Assert.Equal(OrderSamples.Phone, detalle.ContactPhone);
        Assert.Equal(OrderSamples.Email, detalle.ContactEmail);
        Assert.Null((await svc.GetAsync(retiro.Id, default))!.DeliveryAddress);   // el retiro no tiene direccion
    }

    // ---- motivo de la cancelacion ----
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ab")]
    public async Task Cancelar_sin_motivo_o_con_un_motivo_muy_corto_se_rechaza_sin_tocar_nada(string? note)
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var stock = new ScriptedStock(); var refunds = new ScriptedRefunds();

        var r = await Svc(repo, stock, refunds).ChangeStatusAsync(o.Id, "Cancelado", default, "Admin Uno", "sub-admin-1", note);

        Assert.Equal(ChangeStatusOutcome.InvalidNote, r.Outcome);
        Assert.Equal(0, refunds.Calls);   // no se devolvio plata ni se libero stock
        Assert.Equal(0, stock.Releases);
        Assert.Equal(OrderStatus.Confirmado, o.Status);
    }

    [Fact]
    public async Task Un_motivo_de_mas_de_200_caracteres_se_rechaza()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var r = await Svc(repo, new ScriptedStock()).ChangeStatusAsync(o.Id, "Cancelado", default, note: new string('x', 201));
        Assert.Equal(ChangeStatusOutcome.InvalidNote, r.Outcome);
        Assert.Equal(OrderStatus.Confirmado, o.Status);
    }

    // ---- el motivo se valida como la tabla: caracteres (no unidades UTF-16), minimo para toda nota y texto que la base guarda ----
    [Theory]
    [InlineData("Cancelado", "🙂🙂")]       // 2 caracteres (4 unidades UTF-16): .Length diria 4 y pasaria el minimo de 3, la base ve 2
    [InlineData("Cancelado", "ok")]
    [InlineData("Cancelado", "mo\0tivo")]  // NUL: PostgreSQL no lo guarda
    [InlineData("Entregado", "🙂🙂")]
    [InlineData("Entregado", "ok")]        // el minimo de 3 tambien vale al marcar como entregado: el CHECK de la tabla vale para cualquier nota
    [InlineData("Entregado", "mo\0tivo")]
    public async Task Un_motivo_que_la_base_rechazaria_responde_InvalidNote_sin_tocar_el_cobro_ni_el_stock(string status, string note)
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var stock = new ScriptedStock(); var refunds = new ScriptedRefunds();

        var r = await Svc(repo, stock, refunds).ChangeStatusAsync(o.Id, status, default, note: note);

        Assert.Equal(ChangeStatusOutcome.InvalidNote, r.Outcome);
        Assert.Equal(0, refunds.Calls);
        Assert.Equal(0, stock.Releases);
        Assert.Equal(0, repo.Flushes);   // ni siquiera se abrio la escritura
        Assert.Equal(0, repo.Saves);
        Assert.Equal(OrderStatus.Confirmado, o.Status);
    }

    [Theory]
    [InlineData("Cancelado", 3)]     // 3 emojis = 3 caracteres (6 unidades): justo el minimo
    [InlineData("Entregado", 3)]
    [InlineData("Cancelado", 200)]   // 200 emojis = 200 caracteres (400 unidades): justo el maximo
    public async Task Un_motivo_con_emojis_se_cuenta_en_caracteres_como_la_base(string status, int emojis)
    {
        var note = string.Concat(Enumerable.Repeat("🙂", emojis));
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);

        var r = await Svc(repo, new ScriptedStock()).ChangeStatusAsync(o.Id, status, default, note: note);

        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
        Assert.Equal(note, o.History.Last().Note);
    }

    [Fact]
    public async Task Un_motivo_de_201_emojis_se_rechaza()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var r = await Svc(repo, new ScriptedStock()).ChangeStatusAsync(o.Id, "Cancelado", default, note: string.Concat(Enumerable.Repeat("🙂", 201)));
        Assert.Equal(ChangeStatusOutcome.InvalidNote, r.Outcome);
        Assert.Equal(OrderStatus.Confirmado, o.Status);
    }

    private sealed class ProbeRefunds(Func<int> flushes) : IPaymentRefunds
    {
        public int FlushesWhenCalled { get; private set; } = -1;
        public Task<RefundOutcome> RefundAsync(Guid orderId, long amountCents, CancellationToken ct)
        {
            FlushesWhenCalled = flushes();
            return Task.FromResult(RefundOutcome.Refunded);
        }
    }

    [Fact]
    public async Task El_cambio_se_escribe_en_la_transaccion_antes_de_devolver_el_cobro()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var probe = new ProbeRefunds(() => repo.Flushes);

        var r = await new AdminOrderService(repo, new ScriptedStock(), probe, NullLogger<AdminOrderService>.Instance)
            .ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo valido");

        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
        Assert.Equal(1, probe.FlushesWhenCalled);   // cuando se devolvio la plata, la base ya habia aceptado el cambio
        Assert.Equal(1, repo.Saves);
    }

    [Fact]
    public async Task Si_la_base_rechaza_el_cambio_no_se_devuelve_el_cobro_ni_se_libera_el_stock()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o) { SaveFails = true };
        var stock = new ScriptedStock(); var refunds = new ScriptedRefunds();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Svc(repo, stock, refunds).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo valido"));

        Assert.Equal(0, refunds.Calls);   // el pedido no queda "Confirmado con la plata devuelta"
        Assert.Equal(0, stock.Releases);
        Assert.Equal(0, repo.Saves);
        Assert.Equal(OrderStatus.Confirmado, o.Status);
        Assert.DoesNotContain(o.History, h => h.ToStatus == OrderStatus.Cancelado);
    }

    [Fact]
    public async Task Si_falla_la_devolucion_el_cambio_ya_escrito_se_descarta_y_el_pedido_sigue_Confirmado()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var historyBefore = o.History.Count;

        var r = await Svc(repo, new ScriptedStock(), new ScriptedRefunds(RefundOutcome.Unavailable)).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo valido");

        Assert.Equal(ChangeStatusOutcome.RefundFailed, r.Outcome);
        Assert.Equal(1, repo.Flushes);   // se habia escrito dentro de la transaccion...
        Assert.Equal(0, repo.Saves);     // ...pero no se confirmo: la base lo descarta
        Assert.Equal(OrderStatus.Confirmado, o.Status);
        Assert.Equal(historyBefore, o.History.Count);
    }

    [Fact]
    public async Task Cancelar_guarda_el_motivo_y_el_id_del_admin_en_el_historial()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var r = await Svc(repo, new ScriptedStock()).ChangeStatusAsync(o.Id, "Cancelado", default, "Luciano Casais", "sub-luciano", "  El cliente pidio cancelarlo  ");
        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);

        var last = (await Svc(repo, new ScriptedStock()).HistoryAsync(o.Id, default))!.Last();
        Assert.Equal("Cancelado", last.To);
        Assert.Equal("El cliente pidio cancelarlo", last.Note);   // sin los espacios sobrantes
        Assert.Equal("Admin", last.ActorType);
        Assert.Equal("Luciano Casais", last.ActorName);
        Assert.Equal("sub-luciano", last.ActorId);
    }

    [Fact]
    public async Task Marcar_como_entregado_no_pide_motivo_y_si_se_manda_se_guarda()
    {
        var sin = NewOrder(); var con = NewOrder();
        var repo = new InMemoryAdminOrders(sin, con);

        Assert.Equal(ChangeStatusOutcome.Changed, (await Svc(repo, new ScriptedStock()).ChangeStatusAsync(sin.Id, "Entregado", default)).Outcome);
        Assert.Equal(ChangeStatusOutcome.Changed, (await Svc(repo, new ScriptedStock()).ChangeStatusAsync(con.Id, "Entregado", default, note: "Lo retiro su hermana")).Outcome);

        Assert.Null((await Svc(repo, new ScriptedStock()).HistoryAsync(sin.Id, default))!.Last().Note);
        Assert.Equal("Lo retiro su hermana", (await Svc(repo, new ScriptedStock()).HistoryAsync(con.Id, default))!.Last().Note);
    }

    // ---- dos cambios a la vez sobre el mismo pedido ----
    [Fact]
    public async Task Entregar_y_cancelar_a_la_vez_gana_uno_solo_y_el_otro_recibe_el_estado_nuevo()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var gate = new TaskCompletionSource();
        var stock = new ScriptedStock();
        var refunds = new ScriptedRefunds(gate: gate.Task);   // la cancelacion queda "en curso" mientras devuelve el cobro

        var cancel = Svc(repo, stock, refunds).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Error en el pedido");
        while (refunds.Calls == 0) await Task.Yield();   // la cancelacion ya tiene tomado el pedido
        var deliver = Svc(repo, stock, refunds).ChangeStatusAsync(o.Id, "Entregado", default);
        await Task.Delay(100);
        Assert.False(deliver.IsCompleted);   // el segundo espera: no ve Confirmado hasta que el primero termine

        gate.SetResult();
        var results = await Task.WhenAll(cancel, deliver);

        Assert.Equal(ChangeStatusOutcome.Changed, results[0].Outcome);
        Assert.Equal(ChangeStatusOutcome.InvalidTransition, results[1].Outcome);
        Assert.Contains("Cancelado", results[1].Detail);
        Assert.Equal(OrderStatus.Cancelado, o.Status);
        Assert.Equal(1, refunds.Calls);
        var adminRows = (await Svc(repo, stock, refunds).HistoryAsync(o.Id, default))!.Where(h => h.ActorType == "Admin").ToList();
        Assert.Single(adminRows);   // una sola fila del admin: no queda "Entregado" ni una cancelacion repetida
    }

    [Fact]
    public async Task Un_segundo_admin_no_espera_a_Inventario_porque_el_pedido_ya_esta_confirmado_como_Cancelado()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var gate = new TaskCompletionSource();
        var stock = new ScriptedStock(gate: gate.Task);   // la liberacion del stock queda "en curso"
        var refunds = new ScriptedRefunds();

        var cancel = Svc(repo, stock, refunds).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Error en el pedido");
        while (stock.Releases == 0) await Task.Yield();   // el pedido ya se confirmo y ahora se libera el stock

        var deliver = Svc(repo, stock, refunds).ChangeStatusAsync(o.Id, "Entregado", default);
        Assert.Same(deliver, await Task.WhenAny(deliver, Task.Delay(2000)));   // contesta sin esperar a Inventario
        Assert.Equal(ChangeStatusOutcome.InvalidTransition, (await deliver).Outcome);   // ya termino (WhenAny): await no espera
        Assert.False(cancel.IsCompleted);   // y la cancelacion sigue esperando al stock

        gate.SetResult();
        Assert.Equal(ChangeStatusOutcome.Changed, (await cancel).Outcome);
        Assert.Equal(1, refunds.Calls);
    }

    [Fact]
    public async Task El_pedido_ya_esta_confirmado_como_Cancelado_cuando_se_llama_a_Inventario()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var savesAlLiberar = -1; var estadoAlLiberar = OrderStatus.Confirmado; var marcaAlLiberar = false;
        var stock = new ScriptedStock(onRelease: () => { savesAlLiberar = repo.Saves; estadoAlLiberar = o.Status; marcaAlLiberar = o.StockReleasePending; });

        var r = await Svc(repo, stock).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");

        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
        Assert.Equal(1, savesAlLiberar);                     // el commit ya se hizo: si Inventario o el proceso fallan, el pedido ya es Cancelado
        Assert.Equal(OrderStatus.Cancelado, estadoAlLiberar);
        Assert.True(marcaAlLiberar);                         // y con la marca puesta, para que el worker termine el trabajo
        Assert.False(o.StockReleasePending);                 // la marca se baja cuando el stock volvio
        Assert.Equal(1, repo.MarkedReleased);
    }

    [Fact]
    public async Task Si_falla_bajar_la_marca_la_cancelacion_igual_se_completa_y_el_worker_la_baja()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o) { MarkFails = true };
        var r = await Svc(repo, new ScriptedStock()).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");

        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
        Assert.Equal(OrderStatus.Cancelado, o.Status);
        Assert.True(o.StockReleasePending);   // el stock volvio pero la marca sigue: el barredor repite la liberacion (idempotente) y la baja
        Assert.True(r.StockReleasePending);
    }

    [Fact]
    public async Task Dos_cancelaciones_a_la_vez_devuelven_el_cobro_una_sola_vez_y_una_sola_fila_de_historial()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var gate = new TaskCompletionSource();
        var stock = new ScriptedStock(gate: gate.Task);
        var refunds = new ScriptedRefunds();

        var first = Svc(repo, stock, refunds).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo uno");
        while (stock.Releases == 0) await Task.Yield();
        var second = Svc(repo, stock, refunds).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo dos");
        gate.SetResult();
        var results = await Task.WhenAll(first, second);

        Assert.Equal(1, results.Count(r => r.Outcome == ChangeStatusOutcome.Changed));
        Assert.Equal(1, results.Count(r => r.Outcome == ChangeStatusOutcome.InvalidTransition));
        Assert.Equal(1, refunds.Calls);
        Assert.Equal(1, stock.Releases);
        Assert.Single((await Svc(repo, stock, refunds).HistoryAsync(o.Id, default))!, h => h.To == "Cancelado");
    }

    [Fact]
    public async Task Si_la_espera_del_bloqueo_se_agota_responde_que_el_pedido_esta_en_uso_sin_tocar_nada()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o) { LockTimesOut = true };
        var stock = new ScriptedStock(); var refunds = new ScriptedRefunds();

        var r = await Svc(repo, stock, refunds).ChangeStatusAsync(o.Id, "Cancelado", default, note: "Motivo de prueba");

        Assert.Equal(ChangeStatusOutcome.Busy, r.Outcome);
        Assert.Equal(0, refunds.Calls);
        Assert.Equal(0, stock.Releases);
    }

    // ---- historial de estados ----
    [Fact]
    public async Task Cancelar_deja_en_el_historial_el_cambio_con_el_nombre_del_admin()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var r = await Svc(repo, new ScriptedStock()).ChangeStatusAsync(o.Id, "Cancelado", default, adminName: "Luciano Casais", note: "Motivo de prueba");
        Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);

        var last = (await Svc(repo, new ScriptedStock()).HistoryAsync(o.Id, default))!.Last();
        Assert.Equal("Confirmado", last.From);
        Assert.Equal("Cancelado", last.To);
        Assert.Null(last.Reason);
        Assert.Equal("Admin", last.ActorType);
        Assert.Equal("Luciano Casais", last.ActorName);
    }

    [Fact]
    public async Task Sin_nombre_en_el_token_el_historial_dice_Admin()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        await Svc(repo, new ScriptedStock()).ChangeStatusAsync(o.Id, "Entregado", default);
        Assert.Equal("Admin", (await Svc(repo, new ScriptedStock()).HistoryAsync(o.Id, default))!.Last().ActorName);
    }

    [Fact]
    public async Task Un_cambio_que_no_se_hace_no_deja_nada_en_el_historial()
    {
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var before = (await Svc(repo, new ScriptedStock()).HistoryAsync(o.Id, default))!.Count;

        await Svc(repo, new ScriptedStock(), new ScriptedRefunds(RefundOutcome.Unavailable)).ChangeStatusAsync(o.Id, "Cancelado", default, "Admin Uno", note: "Motivo de prueba");   // Pagos caido
        await Svc(repo, new ScriptedStock()).ChangeStatusAsync(o.Id, "Confirmado", default, "Admin Uno");   // estado no permitido

        Assert.Equal(before, (await Svc(repo, new ScriptedStock()).HistoryAsync(o.Id, default))!.Count);
    }

    [Fact]
    public async Task Si_el_stock_falla_despues_de_devolver_el_cobro_el_cambio_queda_en_el_historial_una_sola_vez()
    {
        // Inventario caido ya no deshace la cancelacion: el cobro esta devuelto y el pedido se confirma como Cancelado.
        var o = NewOrder(); var repo = new InMemoryAdminOrders(o);
        var before = (await Svc(repo, new ScriptedStock()).HistoryAsync(o.Id, default))!.Count;

        await Svc(repo, new ScriptedStock(failRelease: true)).ChangeStatusAsync(o.Id, "Cancelado", default, "Admin Uno", note: "Motivo de prueba");

        var history = (await Svc(repo, new ScriptedStock()).HistoryAsync(o.Id, default))!;
        Assert.Equal(before + 1, history.Count);
        Assert.Equal("Cancelado", history.Last().To);
    }

    [Fact]
    public async Task El_historial_cuenta_el_pedido_de_punta_a_punta_con_el_motivo_del_rechazo()
    {
        var o = new Order { UserId = "u1", BuyerName = "Cliente Prueba", TotalCents = 1000, IdempotencyKey = "k" };
        o.RecordCreation(OrderActor.Cliente(o.BuyerName));
        Assert.True(o.TryTransition(OrderStatus.Rechazado, RejectionReason.Vencido, OrderActor.Saga));

        var history = (await Svc(new InMemoryAdminOrders(o), new ScriptedStock()).HistoryAsync(o.Id, default))!;
        Assert.Equal(2, history.Count);
        Assert.Null(history[0].From);
        Assert.Equal("Pendiente", history[0].To);
        Assert.Null(history[0].Reason);
        Assert.Equal("Cliente", history[0].ActorType);
        Assert.Equal("Cliente Prueba", history[0].ActorName);
        Assert.Equal("Pendiente", history[1].From);
        Assert.Equal("Rechazado", history[1].To);
        Assert.Equal("Vencido", history[1].Reason);
        Assert.Equal("Sistema", history[1].ActorType);
        Assert.Equal("SAGA (worker)", history[1].ActorName);
    }

    [Fact]
    public async Task Historial_de_un_pedido_inexistente_devuelve_null()
    {
        Assert.Null(await Svc(new InMemoryAdminOrders(NewOrder()), new ScriptedStock()).HistoryAsync(Guid.NewGuid(), default));
    }

    // ---- listado ----
    [Fact]
    public async Task Listado_filtra_por_estado_y_ordena_mas_nuevos_primero()
    {
        var viejo = NewOrder(OrderStatus.Confirmado, minutesAgo: 10);
        var nuevo = NewOrder(OrderStatus.Confirmado, minutesAgo: 1);
        var otro = NewOrder(OrderStatus.Rechazado, minutesAgo: 5);
        var svc = Svc(new InMemoryAdminOrders(viejo, otro, nuevo), new ScriptedStock());

        var (all, _) = await svc.ListAsync(null, 1, 20, default);
        Assert.Equal(3, all!.Total);
        Assert.Equal(nuevo.Id, all.Items[0].Id);

        var (conf, _) = await svc.ListAsync("confirmado", 1, 20, default);
        Assert.Equal(2, conf!.Total);
        Assert.Equal(1, conf.Items[0].ItemCount);   // ItemCount cuenta renglones (1 renglon de 2 unidades)
    }

    [Fact]
    public async Task Listado_con_estado_invalido_devuelve_error()
    {
        var (page, error) = await Svc(new InMemoryAdminOrders(), new ScriptedStock()).ListAsync("xx", 1, 20, default);
        Assert.Null(page);
        Assert.NotNull(error);
    }

    [Fact]
    public async Task Listado_pagina_y_corrige_parametros_invalidos()
    {
        var orders = Enumerable.Range(0, 5).Select(i => NewOrder(minutesAgo: i)).ToArray();
        var svc = Svc(new InMemoryAdminOrders(orders), new ScriptedStock());

        var (p2, _) = await svc.ListAsync(null, 2, 2, default);
        Assert.Equal(2, p2!.Items.Count);
        Assert.Equal(5, p2.Total);
        Assert.Equal(orders[2].Id, p2.Items[0].Id);

        var (bad, _) = await svc.ListAsync(null, 0, 1000, default);
        Assert.Equal(1, bad!.Page);
        Assert.Equal(AdminOrderService.DefaultPageSize, bad.PageSize);
    }

    [Fact]
    public async Task Una_pagina_enorme_se_lleva_al_tope_en_lugar_de_desbordar()
    {
        var svc = Svc(new InMemoryAdminOrders(NewOrder()), new ScriptedStock());
        var (huge, error) = await svc.ListAsync(null, int.MaxValue, 100, default);   // sin el tope, (page - 1) * pageSize desbordaba y la API respondia 500
        Assert.Null(error);
        Assert.Equal(Paging.MaxPage, huge!.Page);
        Assert.Empty(huge.Items);
        Assert.Equal(1, huge.Total);
    }

    [Fact]
    public async Task Detalle_devuelve_el_pedido_o_null()
    {
        var o = NewOrder(); var svc = Svc(new InMemoryAdminOrders(o), new ScriptedStock());
        Assert.Equal(o.Id, (await svc.GetAsync(o.Id, default))!.Id);
        Assert.Null(await svc.GetAsync(Guid.NewGuid(), default));
    }
}
