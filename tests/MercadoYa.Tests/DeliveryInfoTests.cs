using MercadoYa.Modules.Pedidos;
using Xunit;

namespace MercadoYa.Tests;

/// Validacion de los datos de entrega y contacto (B4), sin base de datos.
public class DeliveryInfoTests
{
    private const string Phone = "11 5555-1234";
    private const string Email = "cliente@mercadoya.local";

    [Theory]
    [InlineData("Retiro", DeliveryMethod.Retiro)]
    [InlineData("retiro", DeliveryMethod.Retiro)]
    [InlineData("  ENVIO ", DeliveryMethod.Envio)]
    [InlineData("Envio", DeliveryMethod.Envio)]
    public void La_forma_de_entrega_se_acepta_sin_distinguir_mayusculas(string text, DeliveryMethod expected)
    {
        Assert.True(DeliveryInfo.TryParseMethod(text, out var m));
        Assert.Equal(expected, m);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0")]      // los numeros no valen: se pide el nombre
    [InlineData("1")]
    [InlineData("Correo")]
    [InlineData("Envío")]  // con tilde no es un valor del contrato
    public void Una_forma_de_entrega_desconocida_se_rechaza(string? text)
    {
        Assert.False(DeliveryInfo.TryParseMethod(text, out _));
        Assert.Null(DeliveryInfo.Parse(text, "Calle 123", Phone, Email, out var error));
        Assert.Contains("forma de entrega", error);
    }

    [Fact]
    public void Retiro_ignora_la_direccion_y_la_guarda_vacia()
    {
        var d = DeliveryInfo.Parse("Retiro", "Calle que no se usa 123", Phone, Email, out var error);
        Assert.Null(error);
        Assert.Equal(DeliveryMethod.Retiro, d!.Method);
        Assert.Null(d.Address);
    }

    [Fact]
    public void Envio_con_direccion_y_contacto_validos_se_acepta_y_se_normaliza()
    {
        var d = DeliveryInfo.Parse(" envio ", "  Av. Siempre Viva 742  ", "  11 5555-1234 ", "  cliente@mercadoya.local ", out var error);
        Assert.Null(error);
        Assert.Equal(new DeliveryInfo(DeliveryMethod.Envio, "Av. Siempre Viva 742", "11 5555-1234", "cliente@mercadoya.local"), d);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("      ")]
    [InlineData("Av 1")]   // 4 caracteres: muy corta
    public void Envio_sin_una_direccion_valida_se_rechaza(string? address)
    {
        Assert.Null(DeliveryInfo.Parse("Envio", address, Phone, Email, out var error));
        Assert.Contains("dirección", error);
    }

    [Fact]
    public void La_direccion_admite_hasta_200_caracteres()
    {
        Assert.NotNull(DeliveryInfo.Parse("Envio", new string('a', 200), Phone, Email, out _));
        Assert.Null(DeliveryInfo.Parse("Envio", new string('a', 201), Phone, Email, out var error));
        Assert.Contains("dirección", error);
        Assert.NotNull(DeliveryInfo.Parse("Envio", "12345", Phone, Email, out _));   // el minimo: 5
    }

    [Theory]
    [InlineData("11 5555-1234")]
    [InlineData("1155551234")]
    [InlineData("+54 9 11 5555-1234")]
    [InlineData("(011) 4555-1234")]
    [InlineData("12345678")]               // 8 digitos: el minimo
    [InlineData("123456789012345")]        // 15 digitos: el maximo
    public void Telefonos_validos(string phone) => Assert.NotNull(DeliveryInfo.Parse("Retiro", null, phone, Email, out _));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1234567")]                // 7 digitos
    [InlineData("1234567890123456")]       // 16 digitos
    [InlineData("abc12345678")]            // letras
    [InlineData("11 5555-1234 int 5")]     // texto
    [InlineData("11+55551234")]            // el + solo va al principio
    [InlineData("++5491155551234")]
    [InlineData("11.5555.1234")]           // el punto no se admite
    public void Telefonos_invalidos(string? phone)
    {
        Assert.Null(DeliveryInfo.Parse("Retiro", null, phone, Email, out var error));
        Assert.Contains("teléfono", error);
    }

    [Fact]
    public void El_telefono_admite_hasta_30_caracteres()
    {
        var treinta = "+1 2 3 4 5 6 7 8 9 0 1 2 3 4 5";    // 30 caracteres y 15 digitos
        var treintaYUno = "+1 2 3 4 5 6 7 8 9 0 1 2 3 4  5";   // los mismos 15 digitos con un espacio de mas
        Assert.Equal(30, treinta.Length);
        Assert.Equal(31, treintaYUno.Length);
        Assert.NotNull(DeliveryInfo.Parse("Retiro", null, treinta, Email, out _));
        Assert.Null(DeliveryInfo.Parse("Retiro", null, treintaYUno, Email, out var error));
        Assert.Contains("teléfono", error);
    }

    [Theory]
    [InlineData("a@b.co")]
    [InlineData("nombre.apellido@dominio.com.ar")]
    [InlineData("cliente+tienda@mercadoya.local")]
    public void Emails_validos(string email) => Assert.NotNull(DeliveryInfo.Parse("Retiro", null, Phone, email, out _));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("sin-arroba")]
    [InlineData("a@b")]                    // sin extension
    [InlineData("a b@c.com")]              // espacio
    [InlineData("@x.com")]
    [InlineData("a@@x.com")]
    [InlineData("a@.com")]
    public void Emails_invalidos(string? email)
    {
        Assert.Null(DeliveryInfo.Parse("Retiro", null, Phone, email, out var error));
        Assert.Contains("email", error);
    }

    [Fact]
    public void El_email_admite_hasta_150_caracteres()
    {
        var ok = new string('a', 150 - "@x.co".Length) + "@x.co";
        Assert.Equal(150, ok.Length);
        Assert.NotNull(DeliveryInfo.Parse("Retiro", null, Phone, ok, out _));
        Assert.Null(DeliveryInfo.Parse("Retiro", null, Phone, "a" + ok, out _));
    }

    [Fact]
    public void Se_informa_primero_la_forma_de_entrega_despues_la_direccion_el_telefono_y_el_email()
    {
        Assert.Contains("forma de entrega", Err(null, null, null, null));
        Assert.Contains("dirección", Err("Envio", null, null, null));
        Assert.Contains("teléfono", Err("Envio", "Calle 12345", null, null));
        Assert.Contains("email", Err("Envio", "Calle 12345", Phone, null));
    }

    [Fact]
    public void Compara_con_un_pedido_guardado_sin_distinguir_mayusculas_en_el_email()
    {
        var d = DeliveryInfo.Parse("Envio", "Calle 12345", Phone, "Cliente@MercadoYa.local", out _)!;
        var o = new Order();
        o.SetDelivery(d with { Email = "cliente@mercadoya.local" });
        Assert.True(d.Matches(o));
        Assert.False((d with { Address = "Otra calle 999" }).Matches(o));
        Assert.False((d with { Phone = "11 4444-0000" }).Matches(o));
        Assert.False((d with { Method = DeliveryMethod.Retiro, Address = null }).Matches(o));
    }

    private static string? Err(string? method, string? address, string? phone, string? email)
    {
        Assert.Null(DeliveryInfo.Parse(method, address, phone, email, out var error));
        return error;
    }
}
