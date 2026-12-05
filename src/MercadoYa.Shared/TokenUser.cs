using System.Security.Claims;

namespace MercadoYa.Shared;

/// Datos de la persona que llama, tomados del token de Keycloak (con MapInboundClaims = false los claims conservan sus
/// nombres originales). Lo usan los historiales para registrar quien hizo cada cambio. Funciones puras: se prueban sin token real.
public static class TokenUser
{
    public const int MaxNameLength = 150;

    /// Identificador estable del usuario: el claim `sub` de Keycloak (no cambia aunque cambie el nombre o el email).
    public static string Id(ClaimsPrincipal user) =>
        FirstNonEmpty(user.FindFirst("sub")?.Value, user.FindFirst(ClaimTypes.NameIdentifier)?.Value,
            user.FindFirst("preferred_username")?.Value) ?? "desconocido";

    /// Nombre para mostrar. Prioridad: `name`, luego `given_name` + `family_name`, luego `preferred_username` y por ultimo
    /// `email` (la misma que BuyerInfo). Si el token no trae ninguno, devuelve `fallback`. Recortado a 150 caracteres.
    public static string DisplayName(ClaimsPrincipal user, string fallback)
    {
        var name = FirstNonEmpty(
            user.FindFirst("name")?.Value,
            $"{user.FindFirst("given_name")?.Value} {user.FindFirst("family_name")?.Value}",
            user.FindFirst("preferred_username")?.Value,
            user.FindFirst("email")?.Value) ?? fallback;
        var clean = PgText.Truncate(PgText.Sanitize(name).Trim(), MaxNameLength);   // en caracteres y sin partir un emoji: la base rechaza texto invalido
        return clean.Length == 0 ? fallback : clean;
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.Select(v => v?.Trim()).FirstOrDefault(v => !string.IsNullOrEmpty(v));
}
