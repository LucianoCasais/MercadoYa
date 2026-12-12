using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;
using MercadoYa.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace MercadoYa.Tests;

/// Cancelacion con el stock pendiente contra PostgreSQL real: la marca Order.StockReleasePending (columna, CHECK e indice), la lista
/// y la baja que usa el worker, y el recorrido completo: el admin cancela, Inventario falla despues de devolver el cobro, el pedido
/// queda Cancelado con la marca y el barredor la termina cuando Inventario vuelve.
[Collection("postgres")]
[Trait("Category", "Integracion")]
public sealed class OrderStockReleasePendingTests(PostgresFixture pg)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private PedidosDbContext NewDb() => new(new DbContextOptionsBuilder<PedidosDbContext>().UseNpgsql(pg.ConnectionString).Options);

    /// Inserta un pedido con el estado y la marca indicados, por SQL (para probar la tabla y el barredor sin pasar por la API).
    private async Task<string?> InsertAsync(Guid id, string status, bool pending)
    {
        await using var db = NewDb();
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO pedidos."Order" ("Id","UserId","Status","TotalCents","IdempotencyKey","DeliveryMethod","ContactPhone","ContactEmail","StockReleasePending")
                VALUES ({id}, 'u-stockpend', {status}, 1000, {Guid.NewGuid().ToString("N")}, 'Retiro', {OrderSamples.Phone}, {OrderSamples.Email}, {pending})
                """, Ct);
            return null;
        }
        catch (PostgresException ex) { return ex.SqlState; }
    }

    [Theory]
    [InlineData("Cancelado", true, null)]                                   // la unica combinacion con marca
    [InlineData("Cancelado", false, null)]
    [InlineData("Confirmado", false, null)]
    [InlineData("Confirmado", true, PostgresErrorCodes.CheckViolation)]     // un pedido Confirmado no tiene stock "pendiente": se entregaria con el cobro devuelto
    [InlineData("Entregado", true, PostgresErrorCodes.CheckViolation)]
    [InlineData("Pendiente", true, PostgresErrorCodes.CheckViolation)]
    public async Task La_marca_de_stock_pendiente_solo_puede_estar_en_un_pedido_Cancelado(string status, bool pending, string? esperado)
    {
        Assert.Equal(esperado, await InsertAsync(Guid.NewGuid(), status, pending));
    }

    [Fact]
    public async Task Un_pedido_nuevo_nace_sin_marca_de_stock_pendiente()
    {
        var id = Guid.NewGuid();
        await using (var db = NewDb())
        {
            var order = new Order { Id = id, UserId = "u-stockpend", IdempotencyKey = Guid.NewGuid().ToString("N"), TotalCents = 200000 }.WithContact();
            Assert.True(await new EfOrderRepository(db).TryAddAsync(order, Ct));
        }
        await using var read = NewDb();
        Assert.False((await new EfOrderRepository(read).FindForSagaAsync(id, Ct))!.StockReleasePending);
    }

    [Fact]
    public async Task El_indice_parcial_del_barredor_existe()
    {
        await using var conn = new NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var cmd = new NpgsqlCommand("""SELECT indexdef FROM pg_indexes WHERE schemaname = 'pedidos' AND indexname = 'ix_order_stockrelease'""", conn);
        var def = (string?)await cmd.ExecuteScalarAsync(Ct);
        Assert.NotNull(def);
        Assert.Contains("WHERE", def);   // parcial: solo indexa los pedidos con la marca
    }

    [Fact]
    public async Task El_barredor_lista_solo_los_pedidos_con_la_marca_y_se_la_baja_una_sola_vez()
    {
        Guid pendiente = Guid.NewGuid(), cancelado = Guid.NewGuid(), confirmado = Guid.NewGuid();
        Assert.Null(await InsertAsync(pendiente, "Cancelado", true));
        Assert.Null(await InsertAsync(cancelado, "Cancelado", false));
        Assert.Null(await InsertAsync(confirmado, "Confirmado", false));

        await using (var db = NewDb())
        {
            var listed = await new EfOrderRepository(db).ListPendingStockReleasesAsync(1000, Ct);
            Assert.Contains(pendiente, listed);
            Assert.DoesNotContain(cancelado, listed);
            Assert.DoesNotContain(confirmado, listed);
        }

        await using (var db = NewDb())
        {
            var repo = new EfOrderRepository(db);
            Assert.True(await repo.MarkStockReleasedAsync(pendiente, Ct));
            Assert.False(await repo.MarkStockReleasedAsync(pendiente, Ct));   // el segundo worker ve 0 filas
            Assert.False(await repo.MarkStockReleasedAsync(cancelado, Ct));   // ni lo toca si no tenia la marca
        }

        await using var after = NewDb();
        Assert.DoesNotContain(pendiente, await new EfOrderRepository(after).ListPendingStockReleasesAsync(1000, Ct));
    }

    [Fact]
    public async Task La_lista_respeta_el_tope_y_devuelve_primero_los_que_esperan_hace_mas()
    {
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        foreach (var id in ids) Assert.Null(await InsertAsync(id, "Cancelado", true));
        await using (var db = NewDb())
        {
            // Los hacemos los mas viejos de la tabla, en un orden conocido (el mas viejo es ids[2]).
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE pedidos."Order" SET "UpdatedAt" = now() - interval '3 days' WHERE "Id" = {ids[2]}""", Ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE pedidos."Order" SET "UpdatedAt" = now() - interval '2 days' WHERE "Id" = {ids[0]}""", Ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE pedidos."Order" SET "UpdatedAt" = now() - interval '1 day' WHERE "Id" = {ids[1]}""", Ct);
        }

        await using var read = NewDb();
        var listed = await new EfOrderRepository(read).ListPendingStockReleasesAsync(1, Ct);
        Assert.Single(listed);
        Assert.Equal(ids[2], listed[0]);
    }

    // ---- recorrido completo: cancelar con Inventario caido y que el barredor termine el trabajo ----

    private sealed class ToggleStock : IStockClient
    {
        public bool Down { get; set; } = true;
        public List<(Guid OrderId, StockReleaseReason Reason)> Releases { get; } = [];
        public Task<StockReserveOutcome> ReserveAsync(Guid orderId, IReadOnlyList<OrderLineRequest> items, CancellationToken ct) => Task.FromResult(StockReserveOutcome.Reserved);
        public Task ReleaseAsync(Guid orderId, CancellationToken ct) => ReleaseAsync(orderId, StockReleaseReason.Liberacion, ct);
        public Task ReleaseAsync(Guid orderId, StockReleaseReason reason, CancellationToken ct)
        {
            Releases.Add((orderId, reason));
            if (Down) throw new HttpRequestException("Inventario caido");
            return Task.CompletedTask;
        }
    }

    private sealed class AlwaysRefunds : IPaymentRefunds
    {
        public int Calls;
        public Task<RefundOutcome> RefundAsync(Guid orderId, long amountCents, CancellationToken ct) { Interlocked.Increment(ref Calls); return Task.FromResult(RefundOutcome.Refunded); }
    }

    private async Task<Guid> NewConfirmedOrderAsync()
    {
        var order = new Order { UserId = "u-stockpend", BuyerName = "Ana Gomez", IdempotencyKey = Guid.NewGuid().ToString("N"), TotalCents = 200000 }.WithContact();
        order.RecordCreation(OrderActor.Cliente("Ana Gomez", "sub-cliente"));
        await using var db = NewDb();
        var repo = new EfOrderRepository(db);
        Assert.True(await repo.TryAddAsync(order, Ct));
        Assert.True(await repo.TryFinalizeAsync(order.Id, OrderStatus.Confirmado, null, Ct));
        return order.Id;
    }

    [Fact]
    public async Task Si_Inventario_responde_el_pedido_queda_Cancelado_y_la_marca_se_baja_en_la_base()
    {
        var id = await NewConfirmedOrderAsync();
        var stock = new ToggleStock { Down = false }; var refunds = new AlwaysRefunds();

        await using (var db = NewDb())
        {
            var svc = new AdminOrderService(new EfOrderRepository(db), stock, refunds, NullLogger<AdminOrderService>.Instance);
            var r = await svc.ChangeStatusAsync(id, "Cancelado", Ct, "Luciano Casais", "sub-luciano", "El cliente pidio cancelar");
            Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
            Assert.False(r.StockReleasePending);
        }

        var order = await ReadAsync(id);
        Assert.Equal(OrderStatus.Cancelado, order.Status);
        Assert.False(order.StockReleasePending);   // se guardo con el estado y se bajo al liberar el stock
        Assert.Equal([(id, StockReleaseReason.Cancelacion)], stock.Releases);
        Assert.Equal(1, refunds.Calls);
    }

    [Fact]
    public async Task Si_Inventario_falla_despues_de_devolver_el_cobro_el_pedido_queda_Cancelado_con_la_marca_y_el_barredor_la_termina()
    {
        var id = await NewConfirmedOrderAsync();
        var stock = new ToggleStock(); var refunds = new AlwaysRefunds();

        // 1) El admin cancela con Inventario caido: el cobro se devuelve y el pedido se confirma como Cancelado antes de llamar a Inventario.
        await using (var db = NewDb())
        {
            var svc = new AdminOrderService(new EfOrderRepository(db), stock, refunds, NullLogger<AdminOrderService>.Instance);
            var r = await svc.ChangeStatusAsync(id, "Cancelado", Ct, "Luciano Casais", "sub-luciano", "El cliente pidio cancelar");
            Assert.Equal(ChangeStatusOutcome.Changed, r.Outcome);
            Assert.True(r.StockReleasePending);
        }
        await using (var db = NewDb())
        {
            var repo = new EfOrderRepository(db);
            var order = (await repo.FindForSagaAsync(id, Ct))!;
            Assert.Equal(OrderStatus.Cancelado, order.Status);
            Assert.True(order.StockReleasePending);   // la marca se guardo en la misma transaccion que el estado
            var history = (await repo.HistoryAsync(id, Ct))!;
            Assert.Equal(OrderStatus.Cancelado, history[^1].ToStatus);   // y su fila del historial, con el admin y el motivo
            Assert.Equal("El cliente pidio cancelar", history[^1].Note);
        }
        Assert.Equal(1, refunds.Calls);

        // 2) Inventario sigue caido: el barredor lo intenta y la marca sigue.
        var sweeper = BuildSweeper(stock);
        await sweeper.SweepOnceAsync(Ct);
        Assert.True((await ReadAsync(id)).StockReleasePending);

        // 3) Inventario vuelve: el barredor libera el stock (motivo Cancelacion) y baja la marca.
        stock.Down = false;
        Assert.True(await sweeper.SweepOnceAsync(Ct) >= 1);
        var done = await ReadAsync(id);
        Assert.False(done.StockReleasePending);
        Assert.Equal(OrderStatus.Cancelado, done.Status);
        Assert.Contains((id, StockReleaseReason.Cancelacion), stock.Releases);
        Assert.Equal(1, refunds.Calls);   // la plata no se devolvio de nuevo
    }

    private async Task<Order> ReadAsync(Guid id)
    {
        await using var db = NewDb();
        return (await new EfOrderRepository(db).FindForSagaAsync(id, Ct))!;
    }

    private PendingStockReleaseSweeper BuildSweeper(IStockClient stock)
    {
        var services = new ServiceCollection();
        services.AddScoped<IPendingStockReleaseStore>(_ => new EfOrderRepository(NewDb()));   // un contexto por pasada, como el worker
        services.AddScoped(_ => stock);
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new PendingStockReleaseSweeper(scopes, PendingOrderPolicy.Default, NullLogger<PendingStockReleaseSweeper>.Instance);
    }
}
