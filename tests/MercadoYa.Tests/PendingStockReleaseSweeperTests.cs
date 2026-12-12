using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;
using MercadoYa.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MercadoYa.Tests;

/// Barredor de cancelaciones con el stock pendiente: pide a Inventario que libere el stock (motivo Cancelacion) y baja la marca.
/// Sin BD ni HTTP (la consulta y el UPDATE contra PostgreSQL se prueban en OrderStockReleasePendingTests).
public class PendingStockReleaseSweeperTests
{
    private sealed class FakeStore(params Guid[] pending) : IPendingStockReleaseStore
    {
        public List<Guid> Pending { get; } = [.. pending];
        public List<Guid> Marked { get; } = [];
        public List<int> Limits { get; } = [];

        public Task<IReadOnlyList<Guid>> ListPendingStockReleasesAsync(int limit, CancellationToken ct)
        {
            Limits.Add(limit);
            return Task.FromResult<IReadOnlyList<Guid>>(Pending.ToList());
        }

        public Task<bool> MarkStockReleasedAsync(Guid orderId, CancellationToken ct)
        {
            Marked.Add(orderId);
            return Task.FromResult(Pending.Remove(orderId));
        }
    }

    private sealed class FakeStock : IStockClient
    {
        public HashSet<Guid> FailFor { get; } = [];
        public bool FailAll { get; set; }
        public List<(Guid OrderId, StockReleaseReason Reason)> Releases { get; } = [];

        public Task<StockReserveOutcome> ReserveAsync(Guid orderId, IReadOnlyList<OrderLineRequest> items, CancellationToken ct) =>
            Task.FromResult(StockReserveOutcome.Reserved);

        public Task ReleaseAsync(Guid orderId, CancellationToken ct) => ReleaseAsync(orderId, StockReleaseReason.Liberacion, ct);

        public Task ReleaseAsync(Guid orderId, StockReleaseReason reason, CancellationToken ct)
        {
            Releases.Add((orderId, reason));
            if (FailAll || FailFor.Contains(orderId)) throw new HttpRequestException("Inventario caido");
            return Task.CompletedTask;
        }
    }

    private static PendingStockReleaseSweeper Build(FakeStore store, FakeStock stock)
    {
        var services = new ServiceCollection();
        services.AddScoped<IPendingStockReleaseStore>(_ => store);
        services.AddScoped<IStockClient>(_ => stock);
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new PendingStockReleaseSweeper(scopes, PendingOrderPolicy.Default, NullLogger<PendingStockReleaseSweeper>.Instance);
    }

    [Fact]
    public async Task Libera_el_stock_de_cada_pedido_con_el_motivo_Cancelacion_y_baja_la_marca()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var store = new FakeStore(a, b); var stock = new FakeStock();

        var released = await Build(store, stock).SweepOnceAsync(CancellationToken.None);

        Assert.Equal(2, released);
        Assert.Equal([(a, StockReleaseReason.Cancelacion), (b, StockReleaseReason.Cancelacion)], stock.Releases);   // Cancelacion: devuelve tambien las ventas confirmadas
        Assert.Equal([a, b], store.Marked);
        Assert.Empty(store.Pending);
    }

    [Fact]
    public async Task Pide_a_la_base_un_tope_de_pedidos_por_pasada()
    {
        var store = new FakeStore();
        await Build(store, new FakeStock()).SweepOnceAsync(CancellationToken.None);
        Assert.Equal(PendingStockReleaseSweeper.BatchSize, Assert.Single(store.Limits));
    }

    [Fact]
    public async Task Sin_pedidos_pendientes_no_llama_a_Inventario()
    {
        var stock = new FakeStock();
        Assert.Equal(0, await Build(new FakeStore(), stock).SweepOnceAsync(CancellationToken.None));
        Assert.Empty(stock.Releases);
    }

    [Fact]
    public async Task Si_Inventario_falla_no_baja_la_marca_y_se_reintenta_en_la_proxima_pasada()
    {
        var a = Guid.NewGuid();
        var store = new FakeStore(a); var stock = new FakeStock { FailAll = true };
        var sweeper = Build(store, stock);

        Assert.Equal(0, await sweeper.SweepOnceAsync(CancellationToken.None));
        Assert.Empty(store.Marked);        // la marca sigue: el pedido sigue pendiente
        Assert.Equal([a], store.Pending);

        stock.FailAll = false;             // Inventario vuelve
        Assert.Equal(1, await sweeper.SweepOnceAsync(CancellationToken.None));
        Assert.Equal([a], store.Marked);
        Assert.Empty(store.Pending);
    }

    [Fact]
    public async Task Un_pedido_que_falla_no_frena_a_los_demas()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        var store = new FakeStore(a, b, c); var stock = new FakeStock();
        stock.FailFor.Add(b);

        var released = await Build(store, stock).SweepOnceAsync(CancellationToken.None);

        Assert.Equal(2, released);
        Assert.Equal([a, c], store.Marked);
        Assert.Equal([b], store.Pending);
    }

    [Fact]
    public async Task Despues_de_varios_fallos_seguidos_corta_la_pasada_porque_Inventario_sigue_caido()
    {
        var ids = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();
        var store = new FakeStore(ids); var stock = new FakeStock { FailAll = true };

        await Build(store, stock).SweepOnceAsync(CancellationToken.None);

        Assert.Equal(PendingStockReleaseSweeper.MaxConsecutiveFailures, stock.Releases.Count);   // no insiste con los otros siete
        Assert.Empty(store.Marked);
    }

    [Fact]
    public async Task Un_exito_en_el_medio_reinicia_la_cuenta_de_fallos_seguidos()
    {
        var ids = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        var store = new FakeStore(ids); var stock = new FakeStock();
        stock.FailFor.Add(ids[0]); stock.FailFor.Add(ids[1]); stock.FailFor.Add(ids[3]); stock.FailFor.Add(ids[4]);   // F F ok F F ok: nunca tres seguidos

        var released = await Build(store, stock).SweepOnceAsync(CancellationToken.None);

        Assert.Equal(2, released);
        Assert.Equal(6, stock.Releases.Count);
    }
}
