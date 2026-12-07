using System.Text.RegularExpressions;
using MercadoYa.Modules.Catalogo;
using Xunit;

namespace MercadoYa.Tests;

public class ProductRulesTests
{
    private static CreateProductRequest Valid() => new("Yerba 1 kg", "Con palo", 480000, 1, null, 10);

    [Fact] public void Producto_valido_no_tiene_errores() =>
        Assert.Empty(ProductRules.ValidateCreate(Valid()));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Nombre_es_obligatorio(string? name) =>
        Assert.Contains("name", ProductRules.ValidateCreate(Valid() with { Name = name }).Keys);

    [Fact] public void Nombre_no_supera_150_caracteres() =>
        Assert.Contains("name", ProductRules.ValidateCreate(Valid() with { Name = new string('a', 151) }).Keys);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Precio_debe_ser_positivo(long price) =>
        Assert.Contains("priceCents", ProductRules.ValidateCreate(Valid() with { PriceCents = price }).Keys);

    [Fact]
    public void Un_precio_mayor_al_maximo_dice_cual_es_el_maximo()
    {
        Assert.Empty(ProductRules.ValidateCreate(Valid() with { PriceCents = ProductRules.MaxPriceCents }));
        Assert.Equal(["El precio admite hasta $ 100.000.000."],
            ProductRules.ValidateCreate(Valid() with { PriceCents = ProductRules.MaxPriceCents + 1 })["priceCents"]);
        Assert.Equal(["El precio debe ser mayor a 0."], ProductRules.ValidateCreate(Valid() with { PriceCents = 0 })["priceCents"]);
    }

    // ---- version para la concurrencia optimista del panel ----

    [Fact]
    public void La_version_es_la_misma_para_los_mismos_datos_y_cambia_con_cada_dato_editable()
    {
        var v = ProductRules.Version("Yerba", "Con palo", 480000, 3, null, true);

        Assert.Equal(v, ProductRules.Version("Yerba", "Con palo", 480000, 3, null, true));
        Assert.Matches("^[0-9a-f]{16}$", v);
        Assert.All(new[]
        {
            ProductRules.Version("Yerba!", "Con palo", 480000, 3, null, true),
            ProductRules.Version("Yerb", "aCon palo", 480000, 3, null, true),   // no es una concatenacion: los campos no se mezclan
            ProductRules.Version("Yerba", "Sin palo", 480000, 3, null, true),
            ProductRules.Version("Yerba", "Con palo", 480001, 3, null, true),
            ProductRules.Version("Yerba", "Con palo", 480000, 4, null, true),
            ProductRules.Version("Yerba", "Con palo", 480000, 3, "/img/productos/yerba.svg", true),
            ProductRules.Version("Yerba", "Con palo", 480000, 3, null, false),
        }, other => Assert.NotEqual(v, other));
    }

    [Fact]
    public void La_version_no_depende_del_stock()
    {
        Product Con(int stock) => new() { Name = "Yerba", Description = "", PriceCents = 100, CategoryId = 1, Stock = stock };

        Assert.Equal(ProductRules.Version(Con(10)), ProductRules.Version(Con(0)));
    }

    [Fact] public void Categoria_es_obligatoria() =>
        Assert.Contains("categoryId", ProductRules.ValidateCreate(Valid() with { CategoryId = 0 }).Keys);

    [Fact] public void Stock_inicial_no_puede_ser_negativo() =>
        Assert.Contains("initialStock", ProductRules.ValidateCreate(Valid() with { InitialStock = -1 }).Keys);

    [Theory]
    [InlineData("ftp://x.com/a.png")]
    [InlineData("javascript:alert(1)")]
    [InlineData("imagen.png")]
    [InlineData("data:image/svg+xml;base64,PHN2Zz4=")]
    // Rutas locales fuera del patron /img/productos/<nombre>.<extension>
    [InlineData("/img/productos/../../etc/passwd")]
    [InlineData("/img/productos/../secreto.svg")]
    [InlineData("/img/productos//yerba.svg")]
    [InlineData("/img/productos/sub/yerba.svg")]
    [InlineData("/img/otra-carpeta/yerba.svg")]
    [InlineData("/img/productos/yerba.html")]
    [InlineData("/img/productos/yerba.svg?x=1")]
    [InlineData("/img/productos/Yerba.SVG")]
    [InlineData("/img/productos/yerba mate.svg")]
    [InlineData("/img/productos/-yerba.svg")]
    [InlineData("/img/productos/.svg")]
    [InlineData("//evil.example.com/img/productos/yerba.svg")]
    [InlineData("img/productos/yerba.svg")]
    // URLs que Uri acepta pero el CHECK de la base no ('^https?://\S+$'): la API las rechaza antes (400 y no 500).
    [InlineData("http:/cdn.example.com/yerba.png")]
    [InlineData("https://cdn.example.com/yerba mate.png")]
    public void Imagen_debe_ser_url_http_o_ruta_de_productos(string url)
    {
        var errors = ProductRules.ValidateCreate(Valid() with { ImageUrl = url });
        Assert.Equal([ProductRules.ImageUrlError], errors["imageUrl"]);
    }

    [Theory]
    [InlineData("https://cdn.example.com/yerba.png")]
    [InlineData("HTTPS://CDN.example.com/Yerba.png")]
    [InlineData("http://localhost:3000/img/productos/yerba-mate-1kg.svg")]
    [InlineData("/img/productos/yerba-mate-1kg.svg")]
    [InlineData("/img/productos/fideos-mostachol-500g.png")]
    [InlineData("/img/productos/aceite.jpg")]
    [InlineData("/img/productos/aceite.jpeg")]
    [InlineData("/img/productos/aceite-2.webp")]
    [InlineData("  /img/productos/yerba-mate-1kg.svg  ")]
    public void Imagen_valida(string url) =>
        Assert.Empty(ProductRules.ValidateCreate(Valid() with { ImageUrl = url }));

    /// El ejemplo del mensaje de error se tiene que poder copiar: una ruta valida, de una imagen que existe, y la misma que da el formulario.
    [Fact]
    public void El_ejemplo_de_imagen_que_dan_la_API_y_el_panel_existe()
    {
        var example = Regex.Match(ProductRules.ImageUrlError, @"/img/productos/\S+\.svg").Value;

        Assert.True(ProductRules.IsLocalImagePath(example), $"'{example}' no es una ruta valida");
        Assert.True(File.Exists(PostgresFixture.RepoFile(["web", "public", .. example.Split('/', StringSplitOptions.RemoveEmptyEntries)])));
        Assert.Contains($"una ruta como {example}", File.ReadAllText(PostgresFixture.RepoFile("web", "src", "app", "admin", "product-form.page.ts")));
    }

    [Fact] public void Ruta_local_con_salto_de_linea_no_es_valida() =>
        Assert.False(ProductRules.IsLocalImagePath("/img/productos/yerba.svg\n"));

    // ---- textos que la base no guarda, y largos contados como la base (PgText) ----

    private static string Smiles(int n) => string.Concat(Enumerable.Repeat("🙂", n));   // cada uno: 1 caracter para la base, 2 unidades para .Length
    private static string LoneHigh => ((char)0xD83D).ToString();                         // mitad de un emoji: no es UTF-8 valido

    [Theory]
    [InlineData("Yerba\0mate")]   // NUL: PostgreSQL no lo guarda y el alta terminaba en 500
    [InlineData("\0")]
    [InlineData("Yerba\u0001")]   // control que no es espacio
    public void Nombre_con_caracteres_de_control_se_rechaza(string name) =>
        Assert.Equal(["El nombre no puede incluir caracteres de control."], ProductRules.ValidateCreate(Valid() with { Name = name })["name"]);

    [Theory]
    [InlineData("Con palo\0")]
    [InlineData("\u0007")]
    public void Descripcion_con_caracteres_de_control_se_rechaza(string description) =>
        Assert.Contains("description", ProductRules.ValidateCreate(Valid() with { Description = description }).Keys);

    [Fact]
    public void Un_emoji_partido_por_la_mitad_se_rechaza() =>
        Assert.Equal(["description", "name"], ProductRules.ValidateCreate(Valid() with { Name = "Yerba " + LoneHigh, Description = LoneHigh + "x" }).Keys.Order());

    [Fact]
    public void La_descripcion_admite_saltos_de_linea_y_tabulaciones() =>
        Assert.Empty(ProductRules.ValidateCreate(Valid() with { Description = "Linea 1\r\nLinea 2\n\tcon sangria" }));

    [Fact]
    public void Una_imagen_con_un_NUL_no_es_valida() =>
        Assert.Equal([ProductRules.ImageUrlError], ProductRules.ValidateCreate(Valid() with { ImageUrl = "https://cdn.example.com/a\0.png" })["imageUrl"]);

    [Fact]
    public void El_nombre_se_cuenta_en_caracteres_como_la_base()
    {
        Assert.Empty(ProductRules.ValidateCreate(Valid() with { Name = Smiles(ProductRules.MaxNameLength) }));   // 150 caracteres, 300 unidades
        Assert.Contains("name", ProductRules.ValidateCreate(Valid() with { Name = Smiles(ProductRules.MaxNameLength + 1) }).Keys);
    }

    [Fact]
    public void La_descripcion_se_cuenta_en_caracteres_y_sin_los_espacios_que_se_recortan()
    {
        Assert.Empty(ProductRules.ValidateCreate(Valid() with { Description = Smiles(ProductRules.MaxDescriptionLength) }));
        Assert.Empty(ProductRules.ValidateCreate(Valid() with { Description = "  " + new string('a', ProductRules.MaxDescriptionLength) + "\n" }));
        Assert.Contains("description", ProductRules.ValidateCreate(Valid() with { Description = new string('a', ProductRules.MaxDescriptionLength + 1) }).Keys);
    }

    [Fact]
    public void Apply_normaliza_espacios_y_url_vacia()
    {
        var p = new Product();
        ProductRules.Apply(p, "  Yerba  ", null, 100, 2, "   ");
        Assert.Equal("Yerba", p.Name);
        Assert.Equal("", p.Description);
        Assert.Null(p.ImageUrl);
        Assert.Equal(2, p.CategoryId);
    }
}
