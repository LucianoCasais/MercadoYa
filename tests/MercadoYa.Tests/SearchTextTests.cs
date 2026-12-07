using MercadoYa.Modules.Catalogo;
using Xunit;

namespace MercadoYa.Tests;

public class SearchTextTests
{
    [Theory]
    [InlineData("Café", "cafe")]
    [InlineData("CAFÉ MOLIDO", "cafe molido")]
    [InlineData("Azúcar, té y limón", "azucar, te y limon")]
    [InlineData("Pingüino", "pinguino")]
    [InlineData("Ñandú", "ñandu")]            // la ñ es otra letra: se mantiene
    [InlineData("yerba", "yerba")]
    [InlineData("", "")]
    public void Fold_pasa_a_minusculas_y_quita_las_tildes(string text, string expected) =>
        Assert.Equal(expected, SearchText.Fold(text));

    [Fact]
    public void Las_tablas_de_reemplazo_tienen_el_mismo_largo() =>
        Assert.Equal(SearchText.Accented.Length, SearchText.Plain.Length);

    [Fact]
    public void Translate_solo_funciona_dentro_de_una_consulta() =>
        Assert.Throws<NotSupportedException>(() => SearchText.Translate("a", "b", "c"));

    [Theory]
    [InlineData("\0")]            // PostgreSQL no acepta el NUL ni como parametro de la consulta: la busqueda terminaba en 500
    [InlineData("caf\0e")]
    [InlineData("yerba\u0001")]
    public void Problem_rechaza_caracteres_de_control(string term) =>
        Assert.Equal("La búsqueda no puede incluir caracteres de control.", SearchText.Problem(term));

    [Fact]
    public void Problem_rechaza_un_emoji_partido_por_la_mitad() =>
        Assert.NotNull(SearchText.Problem("yerba" + (char)0xD83D));

    [Fact]
    public void Problem_cuenta_el_largo_en_caracteres()
    {
        Assert.Null(SearchText.Problem(string.Concat(Enumerable.Repeat("🙂", SearchText.MaxLength))));   // 100 caracteres, 200 unidades
        Assert.Equal($"La búsqueda admite hasta {SearchText.MaxLength} caracteres.", SearchText.Problem(new string('a', SearchText.MaxLength + 1)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("cafe molido")]
    [InlineData("pan\tlactal")]   // los espacios de control la base los acepta
    public void Problem_acepta_las_busquedas_normales(string term) =>
        Assert.Null(SearchText.Problem(term));
}
