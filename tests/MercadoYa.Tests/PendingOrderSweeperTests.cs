using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;
using MercadoYa.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MercadoYa.Tests;

/// Barredor de pedidos Pendiente: vuelve a publicar OrderRequested de lo que reclama. Sin RabbitMQ ni BD (el reclamo atomico
/// contra PostgreSQL se prueba en OrderSagaStoreTests).
public class PendingOrderSweeperTests
{
    private sealed class FakeStore(params Order[] orders) : IPendingOrderStore, ISagaOrderStore
    {
        public List<Order> Orders { get; } = [.. orders];
        public List<(TimeSpan OlderThan, int Limit)> Claims { get; } = [];
        public bool FailClaim { get; set; }

        public Task<IReadOnlyList<Guid>> ClaimStaleAsync(TimeSpan olderThan, int limit, CancellationToken ct)
        {
            if (FailClaim) throw new InvalidOperationException("BD caida");
            Claims.Add((olderThan, limit));
            return Task.FromResult<IReadOnlyList<Guid>>(Orders.Select(o => o.Id).ToList());
        }

        public Task<Order?> FindForSagaAsync(Guid orderId, CancellationToken ct) => Task.FromResult(Orders.FirstOrDefault(o => o.Id == orderId));
        public Task<bool> TryFinalizeAsync(Guid orderId, OrderStatus to, RejectionReason? reason, CancellationToken ct) => Task.FromResult(false);
    }

    private sealed class CapturingPublisher : IOrderPublisher
    {
        public List<OrderRequested> Published { get; } = [];
        public HashSet<Guid> FailFor { get; } = [];
        public Task PublishAsync(OrderRequested message, string correlationId, CancellationToken ct)
        {
            if (FailFor.Contains(message.OrderId)) throw new InvalidOperationException("RabbitMQ caido");
            Published.Add(message);
            return Task.CompletedTask;
        }
    }

    private static Order NewOrder()
    {
        var o = new Order { UserId = "u1", IdempotencyKey = Guid.NewGuid().ToString(), TotalCents = 960000 };
        o.Items.Add(new OrderItem { OrderId = o.Id, ProductId = 7, ProductName = "Yerba", UnitPriceCents = 480000, Quantity = 2 });
        return o;
    }

    private static PendingOrderSweeper Build(FakeStore store, CapturingPublisher publisher, PendingOrderPolicy? policy = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<IPendingOrderStore>(_ => store);
        services.AddScoped<ISagaOrderStore>(_ => store);
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new PendingOrderSweeper(scopes, publisher, policy ?? PendingOrderPolicy.Default, NullLogger<PendingOrderSweeper>.Instance);
    }

    [Fact]
    public async Task Vuelve_a_publicar_los_pedidos_que_reclama_con_su_contenido_de_la_BD()
    {
        var a = NewOrder(); var b = NewOrder();
        var store = new FakeStore(a, b); var publisher = new CapturingPublisher();

        var count = await Build(store, publisher).SweepOnceAsync(CancellationToken.None);

        Assert.Equal(2, count);
        Assert.Equal([a.Id, b.Id], publisher.Published.Select(m => m.OrderId));
        var first = publisher.Published[0];
        Assert.Equal("u1", first.UserId);
        Assert.Equal(960000, first.TotalCents);
        Assert.Equal(new OrderItemMessage(7, 2), Assert.Single(first.Items));
    }

    [Fact]
    public async Task Reclama_con_el_plazo_de_la_politica_y_un_tope_por_pasada()
    {
        var store = new FakeStore();
        var policy = new PendingOrderPolicy(TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(15));

        await Build(store, new CapturingPublisher(), policy).SweepOnceAsync(CancellationToken.None);

        Assert.Equal((TimeSpan.FromSeconds(7), PendingOrderSweeper.BatchSize), Assert.Single(store.Claims));
    }

    [Fact]
    public async Task No_publica_un_pedido_que_se_resolvio_entre_el_reclamo_y_la_publicacion()
    {
        var pendiente = NewOrder();
        var resuelto = NewOrder();
        Assert.True(resuelto.TryTransition(OrderStatus.Confirmado));
        var store = new FakeStore(pendiente, resuelto); var publisher = new CapturingPublisher();

        var count = await Build(store, publisher).SweepOnceAsync(CancellationToken.None);

        Assert.Equal(1, count);
        Assert.Equal(pendiente.Id, Assert.Single(publisher.Published).OrderId);
    }

    [Fact]
    public async Task Si_no_se_puede_publicar_un_pedido_sigue_con_los_demas()
    {
        var a = NewOrder(); var b = NewOrder(); var c = NewOrder();
        var store = new FakeStore(a, b, c); var publisher = new CapturingPublisher();
        publisher.FailFor.Add(b.Id);

        var count = await Build(store, publisher).SweepOnceAsync(CancellationToken.None);

        Assert.Equal(2, count);   // el que fallo queda marcado como publicado: se reintenta en el proximo plazo
        Assert.Equal([a.Id, c.Id], publisher.Published.Select(m => m.OrderId));
    }

    [Fact]
    public async Task Sin_pedidos_para_reclamar_no_publica_nada()
    {
        var publisher = new CapturingPublisher();
        Assert.Equal(0, await Build(new FakeStore(), publisher).SweepOnceAsync(CancellationToken.None));
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task Si_la_BD_falla_la_pasada_lanza_y_el_servicio_sigue_vivo_para_la_proxima()
    {
        var store = new FakeStore(NewOrder()) { FailClaim = true };
        var sweeper = Build(store, new CapturingPublisher(), new PendingOrderPolicy(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(50), TimeSpan.FromMinutes(15)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => sweeper.SweepOnceAsync(CancellationToken.None));

        // El bucle del servicio atrapa el error, lo registra y reintenta: se prueba que no termina y que se detiene al cancelar.
        using var cts = new CancellationTokenSource();
        await sweeper.StartAsync(cts.Token);
        await Task.Delay(300);
        store.FailClaim = false;
        await Task.Delay(300);
        await sweeper.StopAsync(CancellationToken.None);
        Assert.NotEmpty(store.Claims);   // despues de recuperarse volvio a reclamar
    }

    [Fact]
    public async Task El_servicio_barre_periodicamente_y_se_detiene_al_cancelar()
    {
        var store = new FakeStore(); var publisher = new CapturingPublisher();
        var sweeper = Build(store, publisher, new PendingOrderPolicy(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(50), TimeSpan.FromMinutes(15)));

        await sweeper.StartAsync(CancellationToken.None);
        await Task.Delay(400);
        await sweeper.StopAsync(CancellationToken.None);

        Assert.True(store.Claims.Count >= 2, $"se esperaban varias pasadas y hubo {store.Claims.Count}");
    }
}
