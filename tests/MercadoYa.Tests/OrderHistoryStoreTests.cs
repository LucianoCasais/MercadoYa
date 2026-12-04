using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace MercadoYa.Tests;

/// Historial de estados (B3) contra PostgreSQL real: el alta, los cambios de la SAGA (UPDATE + INSERT en una sola sentencia),
/// los cambios del admin (EF) y las restricciones CHECK de la tabla pedidos."OrderStatusHistory".
[Collection("postgres")]
[Trait("Category", "Integracion")]
public sealed class OrderHistoryStoreTests(PostgresFixture pg)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private PedidosDbContext NewDb() => new(new DbContextOptionsBuilder<PedidosDbContext>().UseNpgsql(pg.ConnectionString).Options);

    /// Un pedido Pendiente creado como lo hace el checkout: con la primera fila del historial.
    private async Task<Guid> NewOrderAsync(string buyer = "Ana Gomez")
    {
        var order = new Order { UserId = "u-hist", BuyerName = buyer, IdempotencyKey = Guid.NewGuid().ToString("N"), TotalCents = 200000 }.WithContact();
        order.RecordCreation(OrderActor.Cliente(buyer, "sub-cliente"));
        await using var db = NewDb();
        Assert.True(await new EfOrderRepository(db).TryAddAsync(order, Ct));
        return order.Id;
    }

    private async Task<IReadOnlyList<OrderStatusChange>> HistoryAsync(Guid id)
    {
        await using var db = NewDb();
        return (await new EfOrderRepository(db).HistoryAsync(id, Ct))!;
    }

    private async Task<bool> FinalizeAsync(Guid id, OrderStatus to, RejectionReason? reason = null)
    {
        await using var db = NewDb();   // un contexto por llamada, como cada mensaje del worker
        return await new EfOrderRepository(db).TryFinalizeAsync(id, to, reason, Ct);
    }

    [Fact]
    public async Task El_alta_del_pedido_queda_en_el_historial_sin_estado_anterior()
    {
        var id = await NewOrderAsync("Ana Gomez");

        var h = Assert.Single(await HistoryAsync(id));
        Assert.Null(h.FromStatus);
        Assert.Equal(OrderStatus.Pendiente, h.ToStatus);
        Assert.Null(h.Reason);
        Assert.Equal(OrderActorType.Cliente, h.ActorType);
        Assert.Equal("Ana Gomez", h.ActorName);
        Assert.Equal("sub-cliente", h.ActorId);   // las personas quedan con su id de Keycloak
        Assert.Null(h.Note);
        Assert.Equal(id, h.OrderId);
    }

    [Fact]
    public async Task La_SAGA_al_confirmar_agrega_una_fila_a_su_nombre_y_el_segundo_intento_no_agrega_nada()
    {
        var id = await NewOrderAsync();

        Assert.True(await FinalizeAsync(id, OrderStatus.Confirmado));
        Assert.False(await FinalizeAsync(id, OrderStatus.Rechazado, RejectionReason.PagoFallido));   // pierde: el pedido ya no esta Pendiente

        var history = await HistoryAsync(id);
        Assert.Equal(2, history.Count);   // el alta y la confirmacion; quien perdio la carrera no dejo nada
        var confirmed = history[1];
        Assert.Equal(OrderStatus.Pendiente, confirmed.FromStatus);
        Assert.Equal(OrderStatus.Confirmado, confirmed.ToStatus);
        Assert.Null(confirmed.Reason);
        Assert.Equal(OrderActorType.Sistema, confirmed.ActorType);
        Assert.Equal("SAGA (worker)", confirmed.ActorName);
        Assert.Null(confirmed.ActorId);   // el sistema no tiene id
    }

    [Fact]
    public async Task Un_rechazo_de_la_SAGA_guarda_el_motivo_en_el_historial()
    {
        var id = await NewOrderAsync();

        Assert.True(await FinalizeAsync(id, OrderStatus.Rechazado, RejectionReason.Vencido));

        var rejected = (await HistoryAsync(id))[1];
        Assert.Equal(OrderStatus.Rechazado, rejected.ToStatus);
        Assert.Equal(RejectionReason.Vencido, rejected.Reason);
    }

    [Fact]
    public async Task Un_pedido_inexistente_no_deja_historial_y_su_consulta_devuelve_null()
    {
        var missing = Guid.NewGuid();
        Assert.False(await FinalizeAsync(missing, OrderStatus.Confirmado));

        await using var db = NewDb();
        Assert.Null(await new EfOrderRepository(db).HistoryAsync(missing, Ct));
    }

    [Fact]
    public async Task Dos_workers_a_la_vez_dejan_una_sola_fila_de_cambio_la_del_que_gano()
    {
        for (var round = 0; round < 20; round++)
        {
            var id = await NewOrderAsync();
            var start = new TaskCompletionSource();
            var confirm = Task.Run(async () => { await start.Task; return await FinalizeAsync(id, OrderStatus.Confirmado); });
            var reject = Task.Run(async () => { await start.Task; return await FinalizeAsync(id, OrderStatus.Rechazado, RejectionReason.StockNoDisponible); });
            start.SetResult();
            var results = await Task.WhenAll(confirm, reject);
            Assert.Single(results, won => won);

            var history = await HistoryAsync(id);
            Assert.Equal(2, history.Count);   // el alta y UN cambio: el estado y su historial siempre coinciden
            await using var db = NewDb();
            var order = await new EfOrderRepository(db).FindForSagaAsync(id, Ct);
            Assert.Equal(order!.Status, history[1].ToStatus);
            Assert.Equal(order.Reason, history[1].Reason);
        }
    }

    [Fact]
    public async Task El_cambio_del_admin_queda_a_su_nombre_despues_del_de_la_SAGA_y_en_orden()
    {
        var id = await NewOrderAsync();
        Assert.True(await FinalizeAsync(id, OrderStatus.Confirmado));

        await using (var db = NewDb())
        {
            var repo = new EfOrderRepository(db);
            var order = await repo.FindAsync(id, Ct);
            Assert.True(order!.TryTransition(OrderStatus.Cancelado, actor: OrderActor.Admin("Luciano Casais", "sub-luciano"), note: "El cliente pidio cancelar"));
            await repo.SaveAsync(Ct);
        }

        var history = await HistoryAsync(id);
        Assert.Equal(new[] { OrderStatus.Pendiente, OrderStatus.Confirmado, OrderStatus.Cancelado }, history.Select(h => h.ToStatus).ToArray());
        var cancel = history[2];
        Assert.Equal(OrderStatus.Confirmado, cancel.FromStatus);
        Assert.Equal(OrderActorType.Admin, cancel.ActorType);
        Assert.Equal("Luciano Casais", cancel.ActorName);
        Assert.Equal("sub-luciano", cancel.ActorId);
        Assert.Equal("El cliente pidio cancelar", cancel.Note);
    }

    [Fact]
    public async Task Las_restricciones_de_la_tabla_rechazan_filas_incoherentes()
    {
        var id = await NewOrderAsync();
        await using var db = NewDb();

        // Por defecto, una fila de la SAGA (actor Sistema, sin id ni nota).
        async Task<string?> InsertAsync(string from, string to, string? reason, string actorType = "Sistema", string? actorId = null, string? note = null)
        {
            try
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO pedidos."OrderStatusHistory" ("OrderId", "FromStatus", "ToStatus", "Reason", "ActorType", "ActorName", "ActorId", "Note")
                    VALUES ({id}, CAST({from} AS varchar), {to}, CAST({reason} AS varchar), {actorType}, 'prueba', CAST({actorId} AS varchar), CAST({note} AS varchar))
                    """, Ct);
                return null;
            }
            catch (PostgresException ex) { return ex.SqlState; }
        }

        Assert.Equal(PostgresErrorCodes.CheckViolation, await InsertAsync("Pendiente", "Rechazado", null));            // rechazo sin motivo
        Assert.Equal(PostgresErrorCodes.CheckViolation, await InsertAsync("Pendiente", "Confirmado", "SinStock"));     // motivo sin rechazo
        Assert.Equal(PostgresErrorCodes.CheckViolation, await InsertAsync("Pendiente", "Inventado", null));            // estado que no existe
        Assert.Equal(PostgresErrorCodes.CheckViolation, await InsertAsync("Pendiente", "Confirmado", null, "Robot"));   // actor que no existe
        Assert.Equal(PostgresErrorCodes.CheckViolation, await InsertAsync("Pendiente", "Confirmado", null, "Cliente"));   // una persona sin id
        Assert.Equal(PostgresErrorCodes.CheckViolation, await InsertAsync("Pendiente", "Confirmado", null, "Sistema", actorId: "sub-x"));   // el sistema con id
        Assert.Equal(PostgresErrorCodes.CheckViolation, await InsertAsync("Confirmado", "Cancelado", null, "Admin", "sub-admin"));   // cancelar sin motivo
        Assert.Equal(PostgresErrorCodes.CheckViolation, await InsertAsync("Confirmado", "Cancelado", null, "Admin", "sub-admin", "  ab "));   // motivo muy corto
        Assert.Equal(PostgresErrorCodes.StringDataRightTruncation, await InsertAsync("Confirmado", "Entregado", null, "Admin", "sub-admin", new string('x', 201)));   // motivo muy largo: la columna es varchar(200), la rechaza antes que el CHECK
        Assert.Equal(PostgresErrorCodes.CheckViolation, await InsertAsync(null!, "Confirmado", null));                  // sin estado anterior solo en el alta
        Assert.Null(await InsertAsync("Pendiente", "Confirmado", null));                                                 // y una fila valida si entra
        Assert.Null(await InsertAsync("Confirmado", "Cancelado", null, "Admin", "sub-admin", "Motivo valido"));          // tambien la cancelacion firmada y con motivo
    }

    // ---- dos admins cambiando el mismo pedido a la vez (el cambio se hace con la fila bloqueada) ----

    private sealed class SlowStock : IStockClient
    {
        public int Releases;
        public Task<StockReserveOutcome> ReserveAsync(Guid orderId, IReadOnlyList<OrderLineRequest> items, CancellationToken ct) => Task.FromResult(StockReserveOutcome.Reserved);
        public async Task ReleaseAsync(Guid orderId, CancellationToken ct) { Interlocked.Increment(ref Releases); await Task.Delay(150, ct); }   // da tiempo a que el otro admin llegue
    }

    private sealed class CountingRefunds : IPaymentRefunds
    {
        public int Calls;
        public Task<RefundOutcome> RefundAsync(Guid orderId, long amountCents, CancellationToken ct) { Interlocked.Increment(ref Calls); return Task.FromResult(RefundOutcome.Refunded); }
    }

    /// Un admin con su propia request: DbContext y servicio nuevos.
    private async Task<ChangeStatusResult> AdminChangeAsync(Guid id, string status, SlowStock stock, CountingRefunds refunds, string admin, string? note = null)
    {
        await using var db = NewDb();
        var svc = new AdminOrderService(new EfOrderRepository(db), stock, refunds, NullLogger<AdminOrderService>.Instance);
        return await svc.ChangeStatusAsync(id, status, Ct, admin, "sub-" + admin, note);
    }

    [Fact]
    public async Task Dos_admins_a_la_vez_sobre_el_mismo_pedido_ganan_uno_y_el_otro_recibe_409_sin_filas_de_mas()
    {
        for (var round = 0; round < 8; round++)
        {
            var id = await NewOrderAsync();
            Assert.True(await FinalizeAsync(id, OrderStatus.Confirmado));
            var stock = new SlowStock(); var refunds = new CountingRefunds();

            // Entregar vs cancelar en las rondas pares, cancelar vs cancelar en las impares.
            var secondIsDeliver = round % 2 == 0;
            var start = new TaskCompletionSource();
            var a = Task.Run(async () => { await start.Task; return await AdminChangeAsync(id, "Cancelado", stock, refunds, "adminA", "Motivo de A"); });
            var b = Task.Run(async () => { await start.Task; return secondIsDeliver
                ? await AdminChangeAsync(id, "Entregado", stock, refunds, "adminB")
                : await AdminChangeAsync(id, "Cancelado", stock, refunds, "adminB", "Motivo de B"); });
            start.SetResult();
            var results = await Task.WhenAll(a, b);

            Assert.Single(results, r => r.Outcome == ChangeStatusOutcome.Changed);
            Assert.Single(results, r => r.Outcome == ChangeStatusOutcome.InvalidTransition);   // el que llego segundo ve el estado nuevo: 409

            var history = await HistoryAsync(id);
            var adminRows = history.Where(h => h.ActorType == OrderActorType.Admin).ToList();
            Assert.Single(adminRows);   // una sola fila del admin: el estado final y el historial coinciden
            Assert.Equal(3, history.Count);   // alta, confirmacion de la SAGA y el cambio del ganador

            await using var db = NewDb();
            var order = await new EfOrderRepository(db).FindForSagaAsync(id, Ct);
            Assert.Equal(adminRows[0].ToStatus, order!.Status);
            // Solo se devuelve el cobro y se libera el stock si gano la cancelacion, y una sola vez.
            var cancelWon = order.Status == OrderStatus.Cancelado;
            Assert.Equal(cancelWon ? 1 : 0, refunds.Calls);
            Assert.Equal(cancelWon ? 1 : 0, stock.Releases);
        }
    }

    [Fact]
    public async Task Al_borrar_el_pedido_se_borra_su_historial()
    {
        var id = await NewOrderAsync();
        await using var db = NewDb();

        await db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM pedidos."Order" WHERE "Id" = {id}""", Ct);

        var left = await db.Database.SqlQuery<long>($"""SELECT count(*) AS "Value" FROM pedidos."OrderStatusHistory" WHERE "OrderId" = {id}""").SingleAsync(Ct);
        Assert.Equal(0L, left);
    }
}
