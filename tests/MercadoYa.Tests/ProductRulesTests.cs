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

    [Fact] public void Ruta_local_con_salto_de_linea_no_es_valida() =>
        Assert.False(ProductRules.IsLocalImagePath("/img/productos/yerba.svg\n"));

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
