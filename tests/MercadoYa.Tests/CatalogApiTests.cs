using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MercadoYa.Modules.Catalogo;
using MercadoYa.Modules.Inventario;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MercadoYa.Tests;

/// Catalogo por la API real (rutas, validaciones, codigos HTTP) contra PostgreSQL. Cada test crea sus productos con un
/// nombre unico y busca por ese nombre, asi no depende de lo que hayan creado otros tests en la misma base.
[Collection("postgres")]
[Trait("Category", "Integracion")]
public sealed class CatalogApiTests(PostgresFixture pg) : IDisposable
{
    private readonly ApiHost _api = new(pg.ConnectionString);
    private readonly string _tag = "t" + Guid.NewGuid().ToString("N")[..10];   // marca unica de este test en los nombres

    public void Dispose() => _api.Dispose();

    private HttpClient Admin => _api.Client(_api.Token("web", "admin"));
    private HttpClient Public => _api.Client();

    private async Task<int> CategoryIdAsync()
    {
        await using var db = pg.NewContext();
        return await db.Database.SqlQuery<int>($"""SELECT "Id" AS "Value" FROM catalogo."Category" ORDER BY "Id" LIMIT 1""").SingleAsync();
    }

    private async Task<AdminProductDto> CreateAsync(string name, long priceCents = 100000, int stock = 10)
    {
        var r = await Admin.PostAsJsonAsync("/api/v1/admin/products",
            new { name = $"{name} {_tag}", description = "desc", priceCents, categoryId = await CategoryIdAsync(), imageUrl = (string?)null, initialStock = stock });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<AdminProductDto>())!;
    }

    private async Task<PagedResult<ProductDto>> SearchAsync(string search, int page = 1, int pageSize = 12) =>
        (await Public.GetFromJsonAsync<PagedResult<ProductDto>>($"/api/v1/products?search={Uri.EscapeDataString(search)}&page={page}&pageSize={pageSize}"))!;

    /// Cuerpo de la edicion tal como lo arma la web: los datos que se cargaron (con su version) y lo que el admin cambio.
    private static object Edit(AdminProductDto p, string? name = null, long? priceCents = null) =>
        new { name = name ?? p.Name, description = p.Description, priceCents = priceCents ?? p.PriceCents, categoryId = p.CategoryId,
              imageUrl = p.ImageUrl, active = p.Active, version = p.Version };

    private async Task<AdminProductDto> AdminGetAsync(int id) =>
        (await Admin.GetFromJsonAsync<AdminProductDto>($"/api/v1/admin/products/{id}"))!;

    private static async Task<Dictionary<string, string[]>> ErrorsOf(HttpResponseMessage r)
    {
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("errors").Deserialize<Dictionary<string, string[]>>()!;
    }

    // ---- lectura publica ----

    [Fact]
    public async Task La_busqueda_no_distingue_mayusculas_y_encuentra_por_parte_del_nombre()
    {
        await CreateAsync("Yerba Suave");
        await CreateAsync("Cafe Fuerte");

        var r = await SearchAsync($"suave {_tag}".ToUpperInvariant());   // "SUAVE T..." encuentra "Yerba Suave t..."

        Assert.Equal($"Yerba Suave {_tag}", Assert.Single(r.Items).Name);
    }

    [Theory]
    [InlineData("cafe")]      // sin tilde encuentra el nombre con tilde
    [InlineData("CAFÉ")]      // mayusculas con tilde
    [InlineData("Café molí")] // tildes en otra vocal y parte del nombre
    public async Task La_busqueda_no_distingue_tildes(string text)
    {
        await CreateAsync("Café Molido");
        await CreateAsync("Te Verde");

        var publico = await SearchAsync(text, pageSize: 50);
        var admin = await Admin.GetFromJsonAsync<PagedResult<AdminProductDto>>($"/api/v1/admin/products?search={Uri.EscapeDataString(text)}&pageSize=100");

        Assert.Contains(publico.Items, p => p.Name == $"Café Molido {_tag}");
        Assert.DoesNotContain(publico.Items, p => p.Name == $"Te Verde {_tag}");
        Assert.Contains(admin!.Items, p => p.Name == $"Café Molido {_tag}");
    }

    [Fact]
    public async Task El_catalogo_no_filtra_por_categoria_y_un_categoryId_se_ignora()
    {
        // El acta deja fuera los filtros por categoria del catalogo: el parametro ya no existe y la API lo ignora como cualquier
        // parametro desconocido. Con el filtro viejo, pedir otra categoria (sin estos productos) devolvia 0.
        await CreateAsync("Prod A");
        await CreateAsync("Prod B");
        await using var conn = new Npgsql.NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand($"""INSERT INTO catalogo."Category" ("Name") VALUES ('Otra {_tag}') RETURNING "Id" """, conn);
        var otherCategory = (int)(await cmd.ExecuteScalarAsync())!;

        var r = await Public.GetFromJsonAsync<PagedResult<ProductDto>>($"/api/v1/products?search={_tag}&categoryId={otherCategory}");

        Assert.Equal(2, r!.Total);
    }

    [Fact]
    public async Task El_listado_pagina_y_ordena_por_nombre()
    {
        foreach (var n in new[] { "C", "A", "E", "B", "D" }) await CreateAsync($"Prod {n}");

        var first = await SearchAsync(_tag, page: 1, pageSize: 2);
        var third = await SearchAsync(_tag, page: 3, pageSize: 2);
        var beyond = await SearchAsync(_tag, page: 4, pageSize: 2);

        Assert.Equal(5, first.Total);
        Assert.Equal(["Prod A", "Prod B"], first.Items.Select(i => i.Name.Split(' ')[0] + " " + i.Name.Split(' ')[1]));
        Assert.Equal("Prod E", string.Join(' ', Assert.Single(third.Items).Name.Split(' ')[..2]));
        Assert.Empty(beyond.Items);
    }

    [Fact]
    public async Task Un_producto_dado_de_baja_no_aparece_en_la_tienda_pero_si_en_el_admin()
    {
        var p = await CreateAsync("Oculto");
        (await Admin.DeleteAsync($"/api/v1/admin/products/{p.Id}")).EnsureSuccessStatusCode();

        Assert.Empty((await SearchAsync(_tag)).Items);
        Assert.Equal(HttpStatusCode.NotFound, (await Public.GetAsync($"/api/v1/products/{p.Id}")).StatusCode);
        var admin = await Admin.GetFromJsonAsync<AdminProductDto>($"/api/v1/admin/products/{p.Id}");
        Assert.False(admin!.Active);
    }

    [Fact]
    public async Task El_detalle_devuelve_los_datos_del_producto()
    {
        var p = await CreateAsync("Detalle", priceCents: 123456, stock: 7);

        var d = await Public.GetFromJsonAsync<ProductDto>($"/api/v1/products/{p.Id}");

        Assert.Equal((p.Name, 123456L, 7, "desc"), (d!.Name, d.PriceCents, d.Stock, d.Description));
    }

    // ---- ABM del admin ----

    [Fact]
    public async Task El_alta_devuelve_201_con_Location_y_registra_el_stock_inicial()
    {
        var r = await Admin.PostAsJsonAsync("/api/v1/admin/products",
            new { name = $"Alta {_tag}", description = "", priceCents = 5000, categoryId = await CategoryIdAsync(), imageUrl = "https://example.com/a.png", initialStock = 4 });
        var created = await r.Content.ReadFromJsonAsync<AdminProductDto>();

        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        Assert.Equal($"/api/v1/admin/products/{created!.Id}", r.Headers.Location!.ToString());
        Assert.Contains((4, "Inicial", (Guid?)null), await pg.MovementsOfAsync(created.Id));
    }

    [Fact]
    public async Task El_stock_inicial_del_alta_queda_a_nombre_del_admin_del_token()
    {
        var admin = _api.Client(_api.RawToken("web", ["admin"], sub: "sub-alta"));

        var r = await admin.PostAsJsonAsync("/api/v1/admin/products",
            new { name = $"Alta firmada {_tag}", description = "", priceCents = 5000, categoryId = await CategoryIdAsync(), imageUrl = (string?)null, initialStock = 4 });
        var created = await r.Content.ReadFromJsonAsync<AdminProductDto>();

        // El token de prueba no trae nombre: queda "Admin". El usuario (sub) es el que identifica al admin.
        Assert.Equal(("Inicial", "Admin", (string?)"sub-alta", "Admin"), Assert.Single(await pg.ActorsOfAsync(created!.Id)));
    }

    [Fact]
    public async Task El_alta_acepta_una_imagen_servida_por_la_web_y_la_devuelve_en_el_catalogo()
    {
        var r = await Admin.PostAsJsonAsync("/api/v1/admin/products",
            new { name = $"Con imagen {_tag}", description = "", priceCents = 5000, categoryId = await CategoryIdAsync(), imageUrl = " /img/productos/yerba-mate-1kg.svg ", initialStock = 1 });
        var created = await r.Content.ReadFromJsonAsync<AdminProductDto>();
        var publico = await Public.GetFromJsonAsync<JsonElement>($"/api/v1/products/{created!.Id}");

        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        Assert.Equal("/img/productos/yerba-mate-1kg.svg", created.ImageUrl);
        Assert.Equal("/img/productos/yerba-mate-1kg.svg", publico.GetProperty("imageUrl").GetString());
    }

    [Fact]
    public async Task El_alta_rechaza_una_ruta_de_imagen_que_sale_de_la_carpeta_de_productos()
    {
        var r = await Admin.PostAsJsonAsync("/api/v1/admin/products",
            new { name = $"Ruta mala {_tag}", description = "", priceCents = 5000, categoryId = await CategoryIdAsync(), imageUrl = "/img/productos/../../index.html", initialStock = 1 });

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal(["imageUrl"], (await ErrorsOf(r)).Keys);
    }

    [Fact]
    public async Task El_alta_sin_stock_inicial_no_registra_movimiento()
    {
        var p = await CreateAsync("Sin stock", stock: 0);

        Assert.Empty(await pg.MovementsOfAsync(p.Id));
    }

    [Fact]
    public async Task El_alta_invalida_responde_400_con_un_error_por_campo()
    {
        var r = await Admin.PostAsJsonAsync("/api/v1/admin/products",
            new { name = " ", priceCents = 0, categoryId = 0, imageUrl = "ftp://x", initialStock = -1 });

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal(["categoryId", "imageUrl", "initialStock", "name", "priceCents"], (await ErrorsOf(r)).Keys.Order());
    }

    [Fact]
    public async Task El_alta_con_una_categoria_que_no_existe_responde_400()
    {
        var r = await Admin.PostAsJsonAsync("/api/v1/admin/products",
            new { name = $"X {_tag}", priceCents = 100, categoryId = 999999, initialStock = 1 });

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("categoryId", (await ErrorsOf(r)).Keys);
    }

    [Fact]
    public async Task La_edicion_con_una_categoria_que_no_existe_responde_400_y_no_cambia_el_producto()
    {
        var p = await CreateAsync("Con categoria");

        var r = await Admin.PutAsJsonAsync($"/api/v1/admin/products/{p.Id}",
            new { name = "Otro nombre", priceCents = p.PriceCents, categoryId = 999999, active = true });

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal(["La categoría no existe."], (await ErrorsOf(r))["categoryId"]);
        Assert.Equal(p, await AdminGetAsync(p.Id));
    }

    // ---- textos que la base no guarda (NUL) y largos en caracteres: 400, nunca 500 ----

    [Theory]
    [InlineData("/api/v1/products")]         // publica: cualquiera, sin token, obtenia un 500
    [InlineData("/api/v1/admin/products")]
    public async Task Una_busqueda_con_un_NUL_responde_400(string path)
    {
        var client = path.Contains("/admin/") ? Admin : Public;

        var r = await client.GetAsync($"{path}?search={Uri.EscapeDataString("caf\0e")}");

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("search", (await ErrorsOf(r)).Keys);
    }

    [Fact]
    public async Task El_alta_con_un_NUL_en_el_nombre_y_la_descripcion_responde_400_y_no_crea_el_producto()
    {
        var r = await Admin.PostAsJsonAsync("/api/v1/admin/products",
            new { name = $"Yerba\0 {_tag}", description = "con\0palo", priceCents = 100, categoryId = await CategoryIdAsync(), initialStock = 1 });

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal(["description", "name"], (await ErrorsOf(r)).Keys.Order());
        Assert.Empty((await Admin.GetFromJsonAsync<PagedResult<AdminProductDto>>($"/api/v1/admin/products?search={_tag}"))!.Items);
    }

    [Fact]
    public async Task La_edicion_con_un_NUL_responde_400_y_no_cambia_el_producto()
    {
        var p = await CreateAsync("Sin NUL");

        var r = await Admin.PutAsJsonAsync($"/api/v1/admin/products/{p.Id}",
            new { name = p.Name, description = "nueva\0", priceCents = p.PriceCents, categoryId = p.CategoryId, imageUrl = (string?)null, active = true });

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("description", (await ErrorsOf(r)).Keys);
        Assert.Equal("desc", (await Admin.GetFromJsonAsync<AdminProductDto>($"/api/v1/admin/products/{p.Id}"))!.Description);
    }

    [Fact]
    public async Task Un_nombre_de_150_caracteres_con_emojis_se_guarda_y_uno_de_151_responde_400()
    {
        // Cada emoji es 1 caracter para la base (varchar(150)) y 2 unidades para .Length: antes la API rechazaba este nombre.
        var category = await CategoryIdAsync();
        var prefix = $"{_tag} ";
        var name = prefix + string.Concat(Enumerable.Repeat("🙂", ProductRules.MaxNameLength - prefix.Length));

        var created = await Admin.PostAsJsonAsync("/api/v1/admin/products", new { name, priceCents = 100, categoryId = category, initialStock = 0 });
        var tooLong = await Admin.PostAsJsonAsync("/api/v1/admin/products", new { name = name + "🙂", priceCents = 100, categoryId = category, initialStock = 0 });

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(name, (await created.Content.ReadFromJsonAsync<AdminProductDto>())!.Name);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Contains("name", (await ErrorsOf(tooLong)).Keys);
    }

    [Fact]
    public async Task La_edicion_cambia_los_datos_pero_no_el_stock()
    {
        var p = await CreateAsync("Editar", stock: 9);

        var r = await Admin.PutAsJsonAsync($"/api/v1/admin/products/{p.Id}",
            new { name = $"Editado {_tag}", description = "nueva", priceCents = 777, categoryId = p.CategoryId, imageUrl = (string?)null, active = true });
        var edited = await r.Content.ReadFromJsonAsync<AdminProductDto>();

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(($"Editado {_tag}", "nueva", 777L, 9), (edited!.Name, edited.Description, edited.PriceCents, edited.Stock));
    }

    [Fact]
    public async Task Reactivar_con_la_edicion_vuelve_a_mostrar_el_producto()
    {
        var p = await CreateAsync("Reactivar");
        await Admin.DeleteAsync($"/api/v1/admin/products/{p.Id}");

        await Admin.PutAsJsonAsync($"/api/v1/admin/products/{p.Id}",
            new { name = p.Name, description = p.Description, priceCents = p.PriceCents, categoryId = p.CategoryId, imageUrl = p.ImageUrl, active = true });

        Assert.Equal(HttpStatusCode.OK, (await Public.GetAsync($"/api/v1/products/{p.Id}")).StatusCode);
    }

    // ---- dos admins sobre el mismo producto (concurrencia optimista con la version) ----

    [Fact]
    public async Task Dos_admins_editan_el_mismo_producto_y_el_segundo_recibe_409_sin_pisar_el_cambio()
    {
        var p = await CreateAsync("Dos admins", priceCents: 1000);
        var a = await AdminGetAsync(p.Id);   // el admin A abre el formulario
        var b = await AdminGetAsync(p.Id);   // el admin B abre el mismo producto

        var ra = await Admin.PutAsJsonAsync($"/api/v1/admin/products/{p.Id}", Edit(a, priceCents: 2000));
        var rb = await Admin.PutAsJsonAsync($"/api/v1/admin/products/{p.Id}", Edit(b, name: $"Otro nombre {_tag}"));

        Assert.Equal(HttpStatusCode.OK, ra.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, rb.StatusCode);
        var final = await AdminGetAsync(p.Id);
        Assert.Equal((a.Name, 2000L), (final.Name, final.PriceCents));   // el cambio de A sigue ahi
    }

    [Fact]
    public async Task Una_venta_y_un_ajuste_de_stock_mientras_se_edita_no_dan_409()
    {
        var p = await CreateAsync("Venta en el medio", stock: 10);
        var form = await AdminGetAsync(p.Id);
        Assert.Equal(HttpStatusCode.OK, (await Admin.PatchAsJsonAsync($"/api/v1/admin/products/{p.Id}/stock", new { delta = -3 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _api.Client(_api.Token("orders-worker")).PostAsJsonAsync("/internal/v1/stock/reservations",
            new { orderId = Guid.NewGuid(), items = new[] { new { productId = p.Id, quantity = 2 } } })).StatusCode);

        var r = await Admin.PutAsJsonAsync($"/api/v1/admin/products/{p.Id}", Edit(form, name: $"Editado {_tag}"));

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var edited = (await r.Content.ReadFromJsonAsync<AdminProductDto>())!;
        Assert.Equal(($"Editado {_tag}", 5), (edited.Name, edited.Stock));
    }

    [Fact]
    public async Task Guardar_un_formulario_abierto_antes_de_la_baja_da_409_y_no_reactiva_el_producto()
    {
        var p = await CreateAsync("Baja en el medio");
        var form = await AdminGetAsync(p.Id);                       // A abre el formulario (activo)
        await Admin.DeleteAsync($"/api/v1/admin/products/{p.Id}");   // B lo da de baja

        var r = await Admin.PutAsJsonAsync($"/api/v1/admin/products/{p.Id}", Edit(form, priceCents: 5000));

        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.False((await AdminGetAsync(p.Id)).Active);
    }

    [Fact]
    public async Task Cinco_ediciones_simultaneas_con_la_misma_version_guardan_una_sola()
    {
        var p = await CreateAsync("Simultaneas");

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(i =>
            Admin.PutAsJsonAsync($"/api/v1/admin/products/{p.Id}", Edit(p, name: $"Edicion {i} {_tag}"))));

        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(4, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task La_version_es_la_misma_en_el_alta_el_detalle_y_el_listado_y_la_edicion_devuelve_la_nueva()
    {
        var p = await CreateAsync("Version");
        var list = await Admin.GetFromJsonAsync<PagedResult<AdminProductDto>>($"/api/v1/admin/products?search={_tag}");

        Assert.Equal(p.Version, (await AdminGetAsync(p.Id)).Version);
        Assert.Equal(p.Version, Assert.Single(list!.Items).Version);

        var edited = (await (await Admin.PutAsJsonAsync($"/api/v1/admin/products/{p.Id}", Edit(p, priceCents: 4321)))
            .Content.ReadFromJsonAsync<AdminProductDto>())!;
        Assert.NotEqual(p.Version, edited.Version);
        // Con la version que devolvio la edicion se puede seguir editando; sin version, gana la ultima edicion (clientes viejos).
        Assert.Equal(HttpStatusCode.OK, (await Admin.PutAsJsonAsync($"/api/v1/admin/products/{p.Id}", Edit(edited, name: $"Otra {_tag}"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Admin.PutAsJsonAsync($"/api/v1/admin/products/{p.Id}",
            new { name = $"Sin version {_tag}", description = "", priceCents = 1L, categoryId = p.CategoryId, active = true })).StatusCode);
    }

    [Fact]
    public async Task La_baja_es_idempotente_y_un_producto_inexistente_da_404()
    {
        var p = await CreateAsync("Baja");

        Assert.Equal(HttpStatusCode.NoContent, (await Admin.DeleteAsync($"/api/v1/admin/products/{p.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Admin.DeleteAsync($"/api/v1/admin/products/{p.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Admin.DeleteAsync("/api/v1/admin/products/999999999")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Admin.PutAsJsonAsync("/api/v1/admin/products/999999999",
            new { name = "x", priceCents = 1, categoryId = p.CategoryId, active = true })).StatusCode);
    }

    [Fact]
    public async Task El_listado_del_admin_incluye_los_inactivos()
    {
        var activo = await CreateAsync("Activo");
        var inactivo = await CreateAsync("Inactivo");
        await Admin.DeleteAsync($"/api/v1/admin/products/{inactivo.Id}");

        var list = await Admin.GetFromJsonAsync<PagedResult<AdminProductDto>>($"/api/v1/admin/products?search={_tag}");

        Assert.Equal([activo.Id, inactivo.Id], list!.Items.Select(i => i.Id).Order());
    }

    // ---- ajuste de stock del admin ----

    [Theory]
    [InlineData(5, HttpStatusCode.OK)]
    [InlineData(-10, HttpStatusCode.OK)]
    [InlineData(-11, HttpStatusCode.Conflict)]
    [InlineData(0, HttpStatusCode.BadRequest)]
    [InlineData(100001, HttpStatusCode.BadRequest)]
    [InlineData(-100001, HttpStatusCode.BadRequest)]
    [InlineData(int.MaxValue, HttpStatusCode.BadRequest)]
    [InlineData(int.MinValue, HttpStatusCode.BadRequest)]   // con Math.Abs respondia 500 (OverflowException)
    public async Task El_ajuste_de_stock_responde_segun_el_caso(int delta, HttpStatusCode expected)
    {
        var p = await CreateAsync("Ajuste", stock: 10);

        var r = await Admin.PatchAsJsonAsync($"/api/v1/admin/products/{p.Id}/stock", new { delta });

        Assert.Equal(expected, r.StatusCode);
    }

    [Fact]
    public async Task El_ajuste_de_un_producto_inexistente_da_404()
    {
        Assert.Equal(HttpStatusCode.NotFound,
            (await Admin.PatchAsJsonAsync("/api/v1/admin/products/999999999/stock", new { delta = 1 })).StatusCode);
    }

    // ---- reserva interna (worker): datos invalidos dan 400, no 500 ----

    public static TheoryData<string, object> ReservasInvalidas => new()
    {
        { "cuerpo vacio", new { } },
        { "sin items", new { orderId = Guid.NewGuid(), items = Array.Empty<object>() } },
        { "pedido vacio", new { orderId = Guid.Empty, items = new[] { new { productId = 1, quantity = 1 } } } },
        { "cantidad 0", new { orderId = Guid.NewGuid(), items = new[] { new { productId = 1, quantity = 0 } } } },
        { "producto repetido", new { orderId = Guid.NewGuid(), items = new[] { new { productId = 1, quantity = 1 }, new { productId = 1, quantity = 2 } } } },
    };

    [Theory]
    [MemberData(nameof(ReservasInvalidas))]
    public async Task Una_reserva_invalida_responde_400(string caso, object body)
    {
        var r = await _api.Client(_api.Token("orders-worker")).PostAsJsonAsync("/internal/v1/stock/reservations", body);

        Assert.True(r.StatusCode == HttpStatusCode.BadRequest, $"{caso}: {(int)r.StatusCode}");
    }

    [Fact]
    public void La_validacion_de_reserva_acepta_un_pedido_correcto() =>
        Assert.Empty(InventarioModule.ValidateReserve(new ReserveRequest(Guid.NewGuid(), [new StockItem(1, 2), new StockItem(2, 1)])));
}
