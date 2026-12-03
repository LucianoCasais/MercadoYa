using System.Security.Claims;
using MercadoYa.Shared;
using Xunit;

namespace MercadoYa.Tests;

/// TokenUser: id y nombre de quien llama, a partir de los claims del token de Keycloak.
public class TokenUserTests
{
    private static ClaimsPrincipal User(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "test"));

    [Fact]
    public void El_id_es_el_sub_de_Keycloak() =>
        Assert.Equal("6f1c-sub", TokenUser.Id(User(("sub", "6f1c-sub"), ("preferred_username", "ana@x.com"))));

    [Fact]
    public void Sin_sub_usa_el_identificador_y_si_no_hay_nada_lo_marca_desconocido()
    {
        Assert.Equal("id-1", TokenUser.Id(User((ClaimTypes.NameIdentifier, "id-1"))));
        Assert.Equal("desconocido", TokenUser.Id(User()));
    }

    [Theory]
    [InlineData("Ana Admin", "Ana", "Perez", "ana@x.com", "Ana Admin")]   // name primero
    [InlineData("", "Ana", "Perez", "ana@x.com", "Ana Perez")]            // si no, nombre y apellido
    [InlineData("", "", "", "ana@x.com", "ana@x.com")]                     // si no, el usuario (email)
    public void El_nombre_sigue_la_misma_prioridad_que_el_comprador(string name, string given, string family, string username, string expected) =>
        Assert.Equal(expected, TokenUser.DisplayName(
            User(("name", name), ("given_name", given), ("family_name", family), ("preferred_username", username)), fallback: "Admin"));

    [Fact]
    public void Sin_ningun_nombre_usa_el_valor_por_defecto() =>
        Assert.Equal("Admin", TokenUser.DisplayName(User(("sub", "x")), fallback: "Admin"));

    [Fact]
    public void El_nombre_se_recorta_al_largo_de_la_columna() =>
        Assert.Equal(TokenUser.MaxNameLength, TokenUser.DisplayName(User(("name", new string('a', 300))), "Admin").Length);
}
