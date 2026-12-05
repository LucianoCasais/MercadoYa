using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MercadoYa.Tests;

/// Los tres casos que un 500 dejaba pasar porque la API medía distinto que la base (la API contaba unidades UTF-16, PostgreSQL cuenta
/// caracteres): ahora responden 400 y no tocan nada. La API completa en memoria contra la base real.
[Collection("postgres")]
[Trait("Category", "Integracion")]
public sealed class TextLimitsApiTests(PostgresFixture pg) : IDisposable
{
    private readonly ApiHost _api = new(pg.ConnectionString);
    public void Dispose() => _api.Dispose();

    private HttpClient Admin => _api.Client(_api.Token("web", "admin"));
    private HttpClient Cliente => _api.Client(_api.Token("web", "cliente"));
    private PedidosDbContext NewDb() => new(new DbContextOptionsBuilder<PedidosDbContext>().UseNpgsql(pg.ConnectionString).Options);

    private async Task<Guid> ConfirmedOrderAsync()
    {
        var id = Guid.NewGuid();
        await using var db = NewDb();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO pedidos."Order" ("Id","UserId","Status","TotalCents","IdempotencyKey","DeliveryMethod","ContactPhone","ContactEmail")
            VALUES ({id}, 'u-texto', 'Confirmado', 1000, {Guid.NewGuid().ToString("N")}, 'Retiro', {OrderSamples.Phone}, {OrderSamples.Email})
            """);
        return id;
    }

    private async Task<(string Status, int Cancelados, int Entregados)> StateOfAsync(Guid id)
    {
        await using var db = NewDb();
        var order = await db.Orders.AsNoTracking().FirstAsync(o => o.Id == id);
        var history = db.Set<OrderStatusChange>().AsNoTracking().Where(h => h.OrderId == id);
        return (order.Status.ToString(), await history.CountAsync(h => h.ToStatus == OrderStatus.Cancelado), await history.CountAsync(h => h.ToStatus == OrderStatus.Entregado));
    }

    private static string Smiles(int n) => string.Concat(Enumerable.Repeat("🙂", n));

    [Fact]
    public async Task Cancelar_con_un_motivo_de_2_emojis_responde_400_y_no_cambia_nada()
    {
        var id = await ConfirmedOrderAsync();

        var r = await Admin.PatchAsJsonAsync($"/api/v1/admin/orders/{id}/status", new { status = "Cancelado", note = "🙂🙂" });

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);   // antes: 500 despues de devolver el cobro y liberar el stock
        Assert.Equal(("Confirmado", 0, 0), await StateOfAsync(id));
    }

    [Fact]
    public async Task Marcar_como_entregado_con_un_motivo_de_menos_de_3_caracteres_responde_400()
    {
        var id = await ConfirmedOrderAsync();

        var r = await Admin.PatchAsJsonAsync($"/api/v1/admin/orders/{id}/status", new { status = "Entregado", note = "ok" });

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);   // antes: 500 (el CHECK de la nota vale para cualquier cambio)
        Assert.Equal(("Confirmado", 0, 0), await StateOfAsync(id));
    }

    [Fact]
    public async Task Comprar_con_envio_a_una_direccion_de_3_emojis_responde_400_y_no_crea_el_pedido()
    {
        var key = Guid.NewGuid().ToString("N");
        var http = Cliente;
        http.DefaultRequestHeaders.Add("Idempotency-Key", key);

        var r = await http.PostAsJsonAsync("/api/v1/orders", new
        {
            items = new[] { new { productId = 1, quantity = 1 } },
            deliveryMethod = "Envio", deliveryAddress = "🏠🏠🏠", contactPhone = OrderSamples.Phone, contactEmail = OrderSamples.Email,
        });

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);   // antes: 500 al guardar el pedido
        Assert.Contains("dirección", (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        await using var db = NewDb();
        Assert.Equal(0, await db.Orders.CountAsync(o => o.IdempotencyKey == key));
    }

    [Fact]
    public async Task Marcar_como_entregado_con_un_motivo_de_3_emojis_se_guarda_tal_cual()
    {
        var id = await ConfirmedOrderAsync();

        var r = await Admin.PatchAsJsonAsync($"/api/v1/admin/orders/{id}/status", new { status = "Entregado", note = "🙂🙂🙂" });   // 3 caracteres: justo el minimo

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        await using var db = NewDb();
        var note = await db.Set<OrderStatusChange>().AsNoTracking().Where(h => h.OrderId == id && h.ToStatus == OrderStatus.Entregado).Select(h => h.Note).SingleAsync();
        Assert.Equal("🙂🙂🙂", note);
    }

    [Fact]
    public async Task Un_motivo_de_200_emojis_se_guarda_y_uno_de_201_se_rechaza()
    {
        var ok = await ConfirmedOrderAsync();
        var tooLong = await ConfirmedOrderAsync();

        Assert.Equal(HttpStatusCode.OK, (await Admin.PatchAsJsonAsync($"/api/v1/admin/orders/{ok}/status", new { status = "Entregado", note = Smiles(200) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Admin.PatchAsJsonAsync($"/api/v1/admin/orders/{tooLong}/status", new { status = "Entregado", note = Smiles(201) })).StatusCode);
        Assert.Equal(("Confirmado", 0, 0), await StateOfAsync(tooLong));
    }
}
