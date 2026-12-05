using System.Security.Claims;
using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;
using Xunit;

namespace MercadoYa.Tests;

/// Largos y caracteres de los textos que van a la base (PgText y quienes lo usan). PostgreSQL mide en caracteres y no admite NUL ni
/// unidades UTF-16 sueltas; .NET mide en unidades UTF-16 (un emoji vale 2). Estas pruebas no necesitan base: las que comparan la API
/// con la tabla estan en TextParityStoreTests.
public class TextRulesTests
{
    private const string Smile = "🙂";                      // U+1F642: 1 caracter, 2 unidades UTF-16
    private static string Smiles(int n) => string.Concat(Enumerable.Repeat(Smile, n));
    private static string LoneHigh => ((char)0xD83D).ToString();   // unidad suelta: no es UTF-8 valido
    private static string LoneLow => ((char)0xDE42).ToString();

    // ---- PgText.Length ----
    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("abc", 3)]
    [InlineData("🙂", 1)]            // .Length diria 2
    [InlineData("🙂🙂", 2)]
    [InlineData("a🏠b", 3)]
    [InlineData("é", 1)]
    public void Length_cuenta_caracteres_como_PostgreSQL(string? text, int expected) => Assert.Equal(expected, PgText.Length(text));

    [Fact]
    public void Length_de_un_emoji_difiere_de_Length_de_dotnet() => Assert.Equal(2, Smile.Length);   // la razon de ser de PgText.Length

    // ---- PgText.IsSafe ----
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("Av. Siempre Viva 742", true)]
    [InlineData("🏠🏠🏠", true)]
    [InlineData("línea 1\nlínea 2\tcon tabulación", true)]   // los espacios de control se guardan bien
    [InlineData("a\0b", false)]                              // NUL
    [InlineData("a\u0001b", false)]                          // control que no es espacio
    public void IsSafe_acepta_solo_lo_que_la_base_puede_guardar(string? text, bool expected) => Assert.Equal(expected, PgText.IsSafe(text));

    [Fact]
    public void IsSafe_rechaza_unidades_UTF16_sueltas()
    {
        Assert.False(PgText.IsSafe("a" + LoneHigh));
        Assert.False(PgText.IsSafe(LoneLow + "a"));
        Assert.False(PgText.IsSafe(LoneHigh + "a"));   // la alta seguida de algo que no es su par
    }

    // ---- PgText.Sanitize / Truncate ----
    [Fact]
    public void Sanitize_quita_NUL_controles_y_unidades_sueltas_y_conserva_los_emojis()
    {
        Assert.Equal("ab🙂c", PgText.Sanitize("a\0b🙂\u0001c" + LoneHigh));
        Assert.Equal("", PgText.Sanitize(null));
        Assert.Equal("texto\nsano", PgText.Sanitize("texto\nsano"));
    }

    [Theory]
    [InlineData("abcdef", 3, "abc")]
    [InlineData("abc", 10, "abc")]
    [InlineData("", 5, "")]
    public void Truncate_recorta_a_la_cantidad_de_caracteres(string text, int max, string expected) => Assert.Equal(expected, PgText.Truncate(text, max));

    [Fact]
    public void Truncate_no_parte_un_emoji_por_la_mitad()
    {
        var cut = PgText.Truncate(Smiles(5), 3);
        Assert.Equal(Smiles(3), cut);
        Assert.True(PgText.IsSafe(cut));    // text[..3] habria dejado una unidad suelta
        Assert.Equal(3, PgText.Length(cut));

        var mixed = PgText.Truncate("a" + Smiles(3), 2);   // 'a' + 1 emoji
        Assert.Equal("a" + Smile, mixed);
    }

    // ---- nombres y notas que van al historial ----
    [Fact]
    public void CleanNote_cuenta_caracteres_y_no_deja_unidades_sueltas()
    {
        var clean = OrderActor.CleanNote(Smiles(250))!;
        Assert.Equal(OrderActor.MaxNoteLength, PgText.Length(clean));
        Assert.True(PgText.IsSafe(clean));
        Assert.Null(OrderActor.CleanNote("  \0 "));
        Assert.Equal("motivo", OrderActor.CleanNote("  motivo\0  "));
    }

    [Fact]
    public void El_nombre_del_actor_con_un_emoji_en_el_limite_no_queda_partido()
    {
        var name = new string('a', OrderActor.MaxNameLength - 1) + Smile + "zzz";   // el emoji cae justo en el borde de los 150
        var actor = OrderActor.Admin(name, "sub-1");
        Assert.True(PgText.IsSafe(actor.Name));
        Assert.Equal(OrderActor.MaxNameLength, PgText.Length(actor.Name));
        Assert.EndsWith(Smile, actor.Name);
    }

    [Fact]
    public void El_nombre_del_comprador_y_el_del_token_se_recortan_en_caracteres_sin_partir_emojis()
    {
        var name = new string('a', BuyerInfo.MaxLength - 1) + Smile + "zzz";
        var buyer = BuyerInfo.Clean(name);
        Assert.True(PgText.IsSafe(buyer));
        Assert.Equal(BuyerInfo.MaxLength, PgText.Length(buyer));

        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("name", name)], "test"));
        var shown = TokenUser.DisplayName(user, "Admin");
        Assert.True(PgText.IsSafe(shown));
        Assert.Equal(TokenUser.MaxNameLength, PgText.Length(shown));
    }

    [Fact]
    public void Un_nombre_con_solo_caracteres_que_la_base_no_guarda_usa_el_nombre_por_defecto()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("name", "\0\u0001")], "test"));
        Assert.Equal("Admin", TokenUser.DisplayName(user, "Admin"));
        Assert.Equal("Cliente", OrderActor.Cliente("\0", "sub-1").Name);
    }

    // ---- direccion y email del pedido ----
    [Fact]
    public void Una_direccion_de_3_emojis_no_alcanza_el_minimo_aunque_dotnet_cuente_6()
    {
        Assert.Null(DeliveryInfo.Parse("Envio", "🏠🏠🏠", OrderSamples.Phone, OrderSamples.Email, out var error));
        Assert.Contains("dirección", error);
        Assert.NotNull(DeliveryInfo.Parse("Envio", "🏠🏠🏠🏠🏠", OrderSamples.Phone, OrderSamples.Email, out _));   // 5 caracteres: justo el minimo
    }

    [Fact]
    public void Una_direccion_se_mide_en_caracteres_tambien_en_el_maximo()
    {
        Assert.NotNull(DeliveryInfo.Parse("Envio", Smiles(DeliveryInfo.MaxAddressLength), OrderSamples.Phone, OrderSamples.Email, out _));   // 200 caracteres (400 unidades)
        Assert.Null(DeliveryInfo.Parse("Envio", Smiles(DeliveryInfo.MaxAddressLength + 1), OrderSamples.Phone, OrderSamples.Email, out _));
    }

    [Theory]
    [InlineData("Av. Siempre \0 Viva 742")]
    [InlineData("Calle\u0001 12345")]
    public void Una_direccion_con_NUL_o_controles_se_rechaza(string address) =>
        Assert.Null(DeliveryInfo.Parse("Envio", address, OrderSamples.Phone, OrderSamples.Email, out _));

    [Fact]
    public void Una_direccion_con_salto_de_linea_adentro_se_acepta_porque_la_base_la_guarda() =>
        Assert.NotNull(DeliveryInfo.Parse("Envio", "Av. Siempre Viva 742\nPiso 3", OrderSamples.Phone, OrderSamples.Email, out _));

    [Theory]
    [InlineData("cliente\0@mercadoya.local")]
    [InlineData("cli\u0001ente@mercadoya.local")]
    public void Un_email_con_NUL_o_controles_se_rechaza(string email) =>
        Assert.Null(DeliveryInfo.Parse("Retiro", null, OrderSamples.Phone, email, out _));

    // ---- AdminOrderService.TryCleanNote (la regla de la nota, igual que el CHECK de la tabla) ----
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Sin_nota_es_valido_y_no_hay_nada_que_guardar(string? note)
    {
        Assert.True(AdminOrderService.TryCleanNote(note, out var clean, out var error));
        Assert.Null(clean);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("ok")]
    [InlineData("🙂🙂")]
    [InlineData("a\0bc")]
    public void Una_nota_corta_o_con_NUL_se_rechaza_con_el_mensaje_del_rango(string note)
    {
        Assert.False(AdminOrderService.TryCleanNote(note, out var clean, out var error));
        Assert.Null(clean);
        Assert.Contains("3 a 200", error);
    }

    [Fact]
    public void Una_nota_valida_se_devuelve_sin_espacios_sobrantes()
    {
        Assert.True(AdminOrderService.TryCleanNote("  🙂🙂🙂  ", out var clean, out _));
        Assert.Equal("🙂🙂🙂", clean);
    }
}
