using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using MercadoYa.Api;
using MercadoYa.Modules.Catalogo;
using MercadoYa.Modules.Inventario;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace MercadoYa.Tests;

/// La API completa (Program real: versionado, auth, cache, health, ProblemDetails) en memoria, contra la BD mercadoya real.
/// Keycloak se reemplaza por una clave de firma del test (igual que en PaymentsHost).
public sealed class ApiHost(string connectionString, Action<IServiceCollection>? configureServices = null) : WebApplicationFactory<CatalogProductLookup>
{
    public const string Issuer = "http://localhost:8081/realms/mercadoya";
    public const string Audience = "mercadoya-api";
    private readonly SymmetricSecurityKey _key = new(RandomNumberGenerator.GetBytes(32));

    /// Logs que escribe la API durante el test (ver CapturingSink).
    public CapturingSink Logs { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Mercadoya", connectionString);
        builder.UseSetting("Keycloak:ClientSecret", "secreto-de-los-tests");   // obligatorio: sin el, la API no arranca
        builder.ConfigureTestServices(s =>
        {
            s.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
            {
                o.Authority = null;
                o.ConfigurationManager = null;
                o.TokenValidationParameters.IssuerSigningKey = _key;
            });
            s.AddSingleton<Serilog.Core.ILogEventSink>(Logs);
            // Sin Payments levantado: el cobro y la devolucion se simulan en memoria (la API real usa gRPC, ver AddGrpcPaymentGateway).
            s.AddScoped<MercadoYa.Modules.Pedidos.IPaymentGateway, MercadoYa.Modules.Pedidos.FakePaymentGateway>();
            s.AddScoped<MercadoYa.Modules.Pedidos.IPaymentRefunds, MercadoYa.Modules.Pedidos.FakePaymentRefunds>();
            configureServices?.Invoke(s);   // el test puede reemplazar otras piezas (por ejemplo el cliente de stock)
        });
    }

    /// Token como los de Keycloak: azp = client, realm_access.roles = roles del usuario.
    public string Token(string azp = "web", params string[] roles) => RawToken(azp, roles);

    /// Token con todos los datos a eleccion, para probar tokens invalidos (vencido, otro emisor, otra audiencia) o un usuario dado.
    public string RawToken(string azp, string[] roles, string? sub = null, string issuer = Issuer, string audience = Audience, int expiresInMinutes = 5) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            NotBefore = DateTime.UtcNow.AddMinutes(Math.Min(0, expiresInMinutes) - 30),
            IssuedAt = DateTime.UtcNow.AddMinutes(Math.Min(0, expiresInMinutes) - 30),
            Expires = DateTime.UtcNow.AddMinutes(expiresInMinutes),
            Claims = new Dictionary<string, object>
            {
                ["azp"] = azp,
                ["sub"] = sub ?? Guid.NewGuid().ToString(),
                ["realm_access"] = new Dictionary<string, object> { ["roles"] = roles },
            },
            SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.HmacSha256),
        });

    public HttpClient Client(string? token = null)
    {
        var http = CreateClient();
        if (token is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }
}

[Collection("postgres")]
[Trait("Category", "Integracion")]
public sealed class ApiTests(PostgresFixture pg) : IDisposable
{
    private readonly ApiHost _api = new(pg.ConnectionString);

    public void Dispose() => _api.Dispose();

    private static string CacheOf(HttpResponseMessage r) => r.Headers.TryGetValues("X-Cache", out var v) ? v.Single() : "(sin header)";

    private async Task<(int Stock, string Cache)> PublicStockAsync(HttpClient http, int productId)
    {
        var r = await http.GetAsync($"/api/v1/products/{productId}");
        r.EnsureSuccessStatusCode();
        return ((await r.Content.ReadFromJsonAsync<ProductDto>())!.Stock, CacheOf(r));
    }

    // ---- cache del catalogo ----

    [Fact]
    public async Task Listado_y_detalle_se_cachean_y_lo_informan_en_X_Cache()
    {
        var p = await pg.NewProductAsync(stock: 10);
        var http = _api.Client();

        Assert.Equal((10, "MISS"), await PublicStockAsync(http, p));
        Assert.Equal((10, "HIT"), await PublicStockAsync(http, p));
        Assert.Equal("MISS", CacheOf(await http.GetAsync("/api/v1/categories")));
        Assert.Equal("HIT", CacheOf(await http.GetAsync("/api/v1/categories")));
    }

    [Fact]
    public async Task Una_reserva_de_stock_del_worker_invalida_la_cache()
    {
        var p = await pg.NewProductAsync(stock: 10);
        var http = _api.Client();
        await PublicStockAsync(http, p);
        Assert.Equal((10, "HIT"), await PublicStockAsync(http, p));

        // El worker reserva por el endpoint interno (token de servicio de orders-worker).
        var reserve = await _api.Client(_api.Token(azp: "orders-worker")).PostAsJsonAsync("/internal/v1/stock/reservations",
            new { orderId = Guid.NewGuid(), items = new[] { new { productId = p, quantity = 3 } } });
        reserve.EnsureSuccessStatusCode();

        Assert.Equal((7, "MISS"), await PublicStockAsync(http, p));   // sin invalidar, la tienda seguiria mostrando 10
    }

    [Fact]
    public async Task La_liberacion_de_stock_invalida_la_cache()
    {
        var p = await pg.NewProductAsync(stock: 10);
        var worker = _api.Client(_api.Token(azp: "orders-worker"));
        var order = Guid.NewGuid();
        (await worker.PostAsJsonAsync("/internal/v1/stock/reservations", new { orderId = order, items = new[] { new { productId = p, quantity = 4 } } })).EnsureSuccessStatusCode();
        var http = _api.Client();
        await PublicStockAsync(http, p);

        (await worker.PostAsync($"/internal/v1/stock/reservations/{order}/release", null)).EnsureSuccessStatusCode();

        Assert.Equal((10, "MISS"), await PublicStockAsync(http, p));
    }

    [Fact]
    public async Task Liberar_con_motivo_Cancelacion_lo_registra_en_el_historial_de_stock()
    {
        var p = await pg.NewProductAsync(stock: 10);
        var worker = _api.Client(_api.Token(azp: "orders-worker"));
        var order = Guid.NewGuid();
        (await worker.PostAsJsonAsync("/internal/v1/stock/reservations", new { orderId = order, items = new[] { new { productId = p, quantity = 4 } } })).EnsureSuccessStatusCode();

        (await worker.PostAsync($"/internal/v1/stock/reservations/{order}/release?reason=Cancelacion", null)).EnsureSuccessStatusCode();

        Assert.Contains((4, "Cancelacion", (Guid?)order), await pg.MovementsOfAsync(p));
        Assert.DoesNotContain(await pg.MovementsOfAsync(p), m => m.Reason == "Liberacion");
    }

    [Fact]
    public async Task Liberar_con_un_motivo_desconocido_responde_400_y_no_toca_el_stock()
    {
        var p = await pg.NewProductAsync(stock: 10);
        var worker = _api.Client(_api.Token(azp: "orders-worker"));
        var order = Guid.NewGuid();
        (await worker.PostAsJsonAsync("/internal/v1/stock/reservations", new { orderId = order, items = new[] { new { productId = p, quantity = 4 } } })).EnsureSuccessStatusCode();

        var r = await worker.PostAsync($"/internal/v1/stock/reservations/{order}/release?reason=Venta", null);

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.DoesNotContain(await pg.MovementsOfAsync(p), m => m.Delta == 4);   // la reserva sigue en pie
    }

    [Fact]
    public async Task Confirmar_la_reserva_responde_200_y_repetirla_tambien()
    {
        var p = await pg.NewProductAsync(stock: 10);
        var worker = _api.Client(_api.Token(azp: "orders-worker"));
        var order = Guid.NewGuid();
        (await worker.PostAsJsonAsync("/internal/v1/stock/reservations", new { orderId = order, items = new[] { new { productId = p, quantity = 4 } } })).EnsureSuccessStatusCode();

        var first = await worker.PostAsync($"/internal/v1/stock/reservations/{order}/confirm", null);
        var again = await worker.PostAsync($"/internal/v1/stock/reservations/{order}/confirm", null);

        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (first.StatusCode, again.StatusCode));
        Assert.Equal("Confirmada", Assert.Single(await pg.ReservationsOfAsync(order)).Status);
        Assert.Equal(6, await pg.StockOfAsync(p));
    }

    [Fact]
    public async Task Confirmar_sin_reserva_responde_404_y_con_el_stock_liberado_409()
    {
        var p = await pg.NewProductAsync(stock: 10);
        var worker = _api.Client(_api.Token(azp: "orders-worker"));
        var order = Guid.NewGuid();
        (await worker.PostAsJsonAsync("/internal/v1/stock/reservations", new { orderId = order, items = new[] { new { productId = p, quantity = 4 } } })).EnsureSuccessStatusCode();
        (await worker.PostAsync($"/internal/v1/stock/reservations/{order}/release", null)).EnsureSuccessStatusCode();

        var sinReserva = await worker.PostAsync($"/internal/v1/stock/reservations/{Guid.NewGuid()}/confirm", null);
        var liberada = await worker.PostAsync($"/internal/v1/stock/reservations/{order}/confirm", null);

        Assert.Equal(HttpStatusCode.NotFound, sinReserva.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, liberada.StatusCode);
        Assert.Equal("application/problem+json", liberada.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Una_reserva_confirmada_solo_vuelve_al_stock_con_la_cancelacion()
    {
        var p = await pg.NewProductAsync(stock: 10);
        var worker = _api.Client(_api.Token(azp: "orders-worker"));
        var order = Guid.NewGuid();
        (await worker.PostAsJsonAsync("/internal/v1/stock/reservations", new { orderId = order, items = new[] { new { productId = p, quantity = 4 } } })).EnsureSuccessStatusCode();
        (await worker.PostAsync($"/internal/v1/stock/reservations/{order}/confirm", null)).EnsureSuccessStatusCode();

        (await worker.PostAsync($"/internal/v1/stock/reservations/{order}/release", null)).EnsureSuccessStatusCode();
        var stockTrasLiberacion = await pg.StockOfAsync(p);
        (await worker.PostAsync($"/internal/v1/stock/reservations/{order}/release?reason=Cancelacion", null)).EnsureSuccessStatusCode();

        Assert.Equal(6, stockTrasLiberacion);   // la compensacion no deshace una venta confirmada
        Assert.Equal(10, await pg.StockOfAsync(p));
        Assert.Contains((4, "Cancelacion", (Guid?)order), await pg.MovementsOfAsync(p));
    }

    // ---- Historial de stock ----

    [Fact]
    public async Task El_ajuste_por_la_API_queda_firmado_por_el_admin_del_token()
    {
        var p = await pg.NewProductAsync(stock: 10);
        var admin = _api.Client(_api.RawToken("web", ["admin"], sub: "sub-ajuste"));

        (await admin.PatchAsJsonAsync($"/api/v1/admin/products/{p}/stock", new { delta = 5 })).EnsureSuccessStatusCode();

        Assert.Equal(("Ajuste", "Admin", (string?)"sub-ajuste", "Admin"), Assert.Single(await pg.ActorsOfAsync(p)));
    }

    [Fact]
    public async Task El_historial_de_stock_muestra_cada_movimiento_con_quien_lo_hizo_y_el_stock_que_quedo()
    {
        var p = await pg.NewProductAsync(stock: 10);
        var admin = _api.Client(_api.RawToken("web", ["admin"], sub: "sub-historial"));
        var worker = _api.Client(_api.Token(azp: "orders-worker"));
        var order = Guid.NewGuid();
        (await admin.PatchAsJsonAsync($"/api/v1/admin/products/{p}/stock", new { delta = 5 })).EnsureSuccessStatusCode();
        (await worker.PostAsJsonAsync("/internal/v1/stock/reservations", new { orderId = order, items = new[] { new { productId = p, quantity = 3 } } })).EnsureSuccessStatusCode();

        var h = await admin.GetFromJsonAsync<StockHistoryDto>($"/api/v1/admin/products/{p}/stock/history");

        Assert.Equal((p, 12, 2, 1, 20), (h!.ProductId, h.Stock, h.Total, h.Page, h.PageSize));
        Assert.Equal(("Venta", -3, 12, "Sistema", (string?)null, (Guid?)order),
            (h.Items[0].Reason, h.Items[0].Delta, h.Items[0].StockAfter, h.Items[0].ActorType, h.Items[0].ActorId, h.Items[0].OrderId));
        Assert.Equal(("Ajuste", 5, 15, "Admin", (string?)"sub-historial"),
            (h.Items[1].Reason, h.Items[1].Delta, h.Items[1].StockAfter, h.Items[1].ActorType, h.Items[1].ActorId));
    }

    [Fact]
    public async Task El_historial_de_un_producto_inexistente_responde_404_y_un_pageSize_excesivo_usa_el_de_por_defecto()
    {
        var admin = _api.Client(_api.Token("web", "admin"));
        var p = await pg.NewProductAsync(stock: 1);

        var missing = await admin.GetAsync($"/api/v1/admin/products/{int.MaxValue}/stock/history");
        var big = await admin.GetFromJsonAsync<StockHistoryDto>($"/api/v1/admin/products/{p}/stock/history?pageSize=5000");

        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("application/problem+json", missing.Content.Headers.ContentType?.MediaType);
        Assert.Equal(20, big!.PageSize);
    }

    [Fact]
    public async Task El_ajuste_de_stock_del_admin_invalida_la_cache()
    {
        var p = await pg.NewProductAsync(stock: 10);
        var http = _api.Client();
        await PublicStockAsync(http, p);

        var adjust = await _api.Client(_api.Token(roles: "admin")).PatchAsJsonAsync($"/api/v1/admin/products/{p}/stock", new { delta = 5 });
        adjust.EnsureSuccessStatusCode();

        Assert.Equal((15, "MISS"), await PublicStockAsync(http, p));
    }

    [Fact]
    public async Task La_edicion_y_la_baja_del_admin_invalidan_la_cache()
    {
        var p = await pg.NewProductAsync(stock: 10);
        var http = _api.Client();
        var admin = _api.Client(_api.Token(roles: "admin"));
        var before = await (await http.GetAsync($"/api/v1/products/{p}")).Content.ReadFromJsonAsync<ProductDto>();

        (await admin.PutAsJsonAsync($"/api/v1/admin/products/{p}", new
        {
            name = "Nombre editado", description = "", priceCents = 123400, categoryId = before!.CategoryId, imageUrl = (string?)null, active = true,
        })).EnsureSuccessStatusCode();
        var edited = await http.GetAsync($"/api/v1/products/{p}");
        var dto = (await edited.Content.ReadFromJsonAsync<ProductDto>())!;
        Assert.Equal(("MISS", "Nombre editado", 123400L), (CacheOf(edited), dto.Name, dto.PriceCents));

        (await admin.DeleteAsync($"/api/v1/admin/products/{p}")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/v1/products/{p}")).StatusCode);
    }

    [Fact]
    public async Task Un_cambio_hecho_por_fuera_de_la_API_no_se_ve_hasta_que_vence_la_cache()
    {
        // Limite conocido (documentado en CatalogCache): solo invalidan los cambios que pasan por la API. Un UPDATE a mano
        // en la base se ve recien cuando vence el TTL (60 s) o con el proximo cambio hecho por la API.
        var p = await pg.NewProductAsync(stock: 10);
        var http = _api.Client();
        await PublicStockAsync(http, p);

        await using (var db = pg.NewContext())
            await db.Database.ExecuteSqlAsync($"""UPDATE catalogo."Product" SET "Stock" = 99 WHERE "Id" = {p}""");

        Assert.Equal((10, "HIT"), await PublicStockAsync(http, p));
    }

    [Fact]
    public async Task Busqueda_demasiado_larga_responde_400()
    {
        var r = await _api.Client().GetAsync($"/api/v1/products?search={new string('a', CatalogoModule.MaxSearchLength + 1)}");

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    // ---- versionado ----

    [Fact]
    public async Task Las_respuestas_informan_las_versiones_soportadas()
    {
        var r = await _api.Client().GetAsync("/api/v1/categories");

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("1.0", r.Headers.GetValues("api-supported-versions").Single());
    }

    [Fact]
    public async Task La_version_tambien_se_puede_escribir_completa()
    {
        Assert.Equal(HttpStatusCode.OK, (await _api.Client().GetAsync("/api/v1.0/categories")).StatusCode);
    }

    [Fact]
    public async Task Una_version_que_no_existe_responde_404_con_ProblemDetails()
    {
        var r = await _api.Client().GetAsync("/api/v2/products");

        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
    }

    // ---- errores con formato ProblemDetails ----

    [Theory]
    [InlineData("GET", "/api/v1/products/999999999", HttpStatusCode.NotFound)]
    [InlineData("GET", "/api/v1/admin/products", HttpStatusCode.Unauthorized)]
    [InlineData("DELETE", "/api/v1/categories", HttpStatusCode.MethodNotAllowed)]
    public async Task Los_errores_sin_cuerpo_salen_como_ProblemDetails(string method, string url, HttpStatusCode expected)
    {
        var r = await _api.Client().SendAsync(new HttpRequestMessage(new HttpMethod(method), url));

        Assert.Equal(expected, r.StatusCode);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
    }

    // ---- health checks ----

    [Fact]
    public async Task Health_live_y_ready_responden_JSON_con_el_estado_de_cada_check()
    {
        var http = _api.Client();

        var live = await http.GetAsync("/health/live");
        var ready = await http.GetAsync("/health/ready");
        using var body = JsonDocument.Parse(await ready.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal("Healthy", body.RootElement.GetProperty("status").GetString());
        var check = Assert.Single(body.RootElement.GetProperty("checks").EnumerateArray());
        Assert.Equal(("mercadoya-db", "Healthy"), (check.GetProperty("name").GetString(), check.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task Con_la_base_caida_ready_da_503_y_dice_que_check_falla_pero_live_sigue_200()
    {
        using var caida = new ApiHost("Host=127.0.0.1;Port=1;Database=mercadoya;Username=x;Password=x;Timeout=2");
        var http = caida.Client();

        var ready = await http.GetAsync("/health/ready");
        using var body = JsonDocument.Parse(await ready.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        var check = Assert.Single(body.RootElement.GetProperty("checks").EnumerateArray());
        Assert.Equal(("mercadoya-db", "Unhealthy"), (check.GetProperty("name").GetString(), check.GetProperty("status").GetString()));
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health/live")).StatusCode);
    }
}
