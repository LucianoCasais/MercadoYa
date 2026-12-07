using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MercadoYa.Tests;

/// POST /api/v1/orders con la API completa en memoria contra PostgreSQL real (checkout en modo Sync, el de appsettings.json).
/// Dos cosas distintas: cuerpos que antes daban 500 y la carrera del doble clic con la misma Idempotency-Key.
/// El cobro se simula en memoria (ApiHost) y el stock es el real: el cliente de stock llama a los endpoints internos de la misma API.
[Collection("postgres")]
[Trait("Category", "Integracion")]
public sealed class CheckoutApiTests : IDisposable
{
    private readonly PostgresFixture _pg;
    private readonly ApiHost _api;

    public CheckoutApiTests(PostgresFixture pg)
    {
        _pg = pg;
        ApiHost? api = null;
        var worker = new Lazy<HttpClient>(() => api!.Client(api.Token(azp: "orders-worker")));
        api = new ApiHost(pg.ConnectionString, s => s.AddSingleton<IStockClient>(_ => new LoopbackStockClient(worker.Value)));
        _api = api;
    }

    public void Dispose() => _api.Dispose();

    private PedidosDbContext NewDb() => new(new DbContextOptionsBuilder<PedidosDbContext>().UseNpgsql(_pg.ConnectionString).Options);

    private static HttpRequestMessage Post(string key, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/orders") { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key);
        return request;
    }

    /// El stock real, sin pasar por HTTP externo: las llamadas del checkout entran por los endpoints internos de la misma API en memoria.
    private sealed class LoopbackStockClient(HttpClient worker) : IStockClient
    {
        public async Task<StockReserveOutcome> ReserveAsync(Guid orderId, IReadOnlyList<OrderLineRequest> items, CancellationToken ct)
        {
            var payload = new { orderId, items = items.Select(i => new { productId = i.ProductId, quantity = i.Quantity }) };
            using var res = await worker.PostAsJsonAsync("/internal/v1/stock/reservations", payload, ct);
            if (res.StatusCode == HttpStatusCode.Conflict) return StockReserveOutcome.InsufficientStock;
            res.EnsureSuccessStatusCode();
            return StockReserveOutcome.Reserved;
        }

        public async Task ReleaseAsync(Guid orderId, CancellationToken ct)
        {
            using var res = await worker.PostAsync($"/internal/v1/stock/reservations/{orderId}/release", null, ct);
            res.EnsureSuccessStatusCode();
        }

        public async Task<StockConfirmOutcome> ConfirmAsync(Guid orderId, CancellationToken ct)
        {
            using var res = await worker.PostAsync($"/internal/v1/stock/reservations/{orderId}/confirm", null, ct);
            if (res.StatusCode == HttpStatusCode.NotFound) return StockConfirmOutcome.NotReserved;
            if (res.StatusCode == HttpStatusCode.Conflict) return StockConfirmOutcome.Released;
            res.EnsureSuccessStatusCode();
            return StockConfirmOutcome.Confirmed;
        }
    }

    [Fact]
    public async Task Un_item_nulo_responde_400_y_no_crea_el_pedido()
    {
        var key = Guid.NewGuid().ToString("N");
        var http = _api.Client(_api.Token("web", "cliente"));

        var r = await http.SendAsync(Post(key, new
        {
            items = new object?[] { null },   // el cuerpo {"items":[null], ...}
            deliveryMethod = "Retiro", contactPhone = OrderSamples.Phone, contactEmail = OrderSamples.Email,
        }));

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);   // antes: 500 (NullReferenceException al leer ProductId de una linea nula)
        Assert.Contains("vacia", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        await using var db = NewDb();
        Assert.Equal(0, await db.Orders.CountAsync(o => o.IdempotencyKey == key));
    }

    [Fact]
    public async Task Dos_lineas_del_mismo_producto_que_desbordan_un_int_al_sumarse_responden_400()
    {
        var key = Guid.NewGuid().ToString("N");
        var http = _api.Client(_api.Token("web", "cliente"));

        var r = await http.SendAsync(Post(key, new
        {
            items = new[] { new { productId = 1, quantity = int.MaxValue }, new { productId = 1, quantity = int.MaxValue } },
            deliveryMethod = "Retiro", contactPhone = OrderSamples.Phone, contactEmail = OrderSamples.Email,
        }));

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);   // antes: 500 (OverflowException en la suma)
        Assert.Contains("99", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        await using var db = NewDb();
        Assert.Equal(0, await db.Orders.CountAsync(o => o.IdempotencyKey == key));
    }

    [Fact]
    public async Task Doble_clic_con_varias_requests_a_la_vez_y_la_misma_clave_deja_un_solo_pedido_y_descuenta_el_stock_una_vez()
    {
        const int requests = 8;
        var productId = await _pg.NewProductAsync(stock: 5);
        var key = Guid.NewGuid().ToString("N");
        var http = _api.Client(_api.Token("web", "cliente"));   // un solo usuario: la clave es unica por usuario
        var body = new
        {
            items = new[] { new { productId, quantity = 1 } },
            deliveryMethod = "Retiro", contactPhone = OrderSamples.Phone, contactEmail = OrderSamples.Email,
        };

        // Todas arrancan juntas: la salida de la puerta es la misma para las 8.
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = Enumerable.Range(0, requests).Select(async _ =>
        {
            await go.Task;
            return await http.SendAsync(Post(key, body));
        }).ToArray();
        go.SetResult();
        var responses = await Task.WhenAll(sent);

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));   // la que crea y las que repiten responden 200
        var ids = new HashSet<Guid>();
        foreach (var r in responses) ids.Add((await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
        Assert.Single(ids);   // todas devuelven el mismo pedido

        await using var db = NewDb();
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.IdempotencyKey == key);   // una sola fila para la clave
        Assert.Equal(ids.Single(), order.Id);
        Assert.Equal(OrderStatus.Confirmado, order.Status);
        Assert.Equal(4, await _pg.StockOfAsync(productId));   // 5 - 1: el stock se descuenta una sola vez
        Assert.Equal(1, (await _pg.MovementsOfAsync(productId)).Count(m => m.Reason == "Venta"));
    }

    [Fact]
    public async Task Si_el_precio_cambio_desde_que_el_cliente_lo_vio_responde_409_con_el_total_actual_y_no_crea_el_pedido()
    {
        var productId = await _pg.NewProductAsync(stock: 5);   // cuesta 1.000,00 (100000 centavos)
        var key = Guid.NewGuid().ToString("N");
        var http = _api.Client(_api.Token("web", "cliente"));

        var r = await http.SendAsync(Post(key, new
        {
            items = new[] { new { productId, quantity = 2 } },
            deliveryMethod = "Retiro", contactPhone = OrderSamples.Phone, contactEmail = OrderSamples.Email,
            expectedTotalCents = 150000,   // el cliente vio 750,00 por unidad
        }));

        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        var problem = await r.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("PriceChanged", problem.GetProperty("code").GetString());
        Assert.Equal(200000, problem.GetProperty("currentTotalCents").GetInt64());
        await using var db = NewDb();
        Assert.Equal(0, await db.Orders.CountAsync(o => o.IdempotencyKey == key));
        Assert.Equal(5, await _pg.StockOfAsync(productId));   // no se reservo nada
    }
}
