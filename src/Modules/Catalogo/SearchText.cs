using MercadoYa.Shared;

namespace MercadoYa.Modules.Catalogo;

/// Busqueda por nombre que ignora mayusculas y tildes: "cafe" encuentra "Café" y "CAFÉ" encuentra "cafe".
/// Del lado de la base se usa translate() de PostgreSQL (funcion incluida, no requiere extensiones ni cambiar el esquema);
/// del lado de la consulta, Fold aplica la misma tabla de reemplazos al texto buscado.
public static class SearchText
{
    /// Largo maximo del texto buscado, en caracteres (como PgText.Length: un emoji cuenta uno).
    public const int MaxLength = 100;

    /// Error del texto buscado, o null si sirve. Lo usan el catalogo publico y el listado del admin. Ademas del largo, rechaza el NUL
    /// y los demas caracteres de control salvo los espacios (PgText.IsSafe): PostgreSQL no acepta el NUL ni como parametro de una
    /// consulta, y la busqueda respondia 500.
    public static string? Problem(string term) =>
        !PgText.IsSafe(term) ? "La busqueda no puede incluir caracteres de control."
        : PgText.Length(term) > MaxLength ? $"La busqueda admite hasta {MaxLength} caracteres."
        : null;

    /// Vocales acentuadas y sus equivalentes sin tilde (misma posicion en las dos cadenas). La ñ se mantiene: es otra letra.
    public const string Accented = "áàäâãéèëêíìïîóòöôõúùüû";
    public const string Plain = "aaaaaeeeeiiiiooooouuuu";

    /// translate(text, from, to) de PostgreSQL. Se mapea en CatalogoDbContext y solo se usa dentro de consultas.
    public static string Translate(string text, string from, string to) =>
        throw new NotSupportedException("SearchText.Translate solo se puede usar dentro de una consulta a la base.");

    /// Texto buscado en minusculas y sin tildes, igual que queda el nombre en la base con lower() + translate().
    public static string Fold(string text) =>
        string.Create(text.Length, text.ToLowerInvariant(), (span, lower) =>
        {
            for (var i = 0; i < lower.Length; i++)
            {
                var k = Accented.IndexOf(lower[i]);
                span[i] = k >= 0 ? Plain[k] : lower[i];
            }
        });

    /// Filtra los productos cuyo nombre contiene el texto, sin distinguir mayusculas ni tildes.
    public static IQueryable<Product> NameContains(this IQueryable<Product> q, string text)
    {
        var folded = Fold(text.Trim());
        return folded.Length == 0 ? q : q.Where(p => Translate(p.Name.ToLower(), Accented, Plain).Contains(folded));
    }
}
