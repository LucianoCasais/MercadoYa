using System.Text;

namespace MercadoYa.Shared;

/// Texto que va a una columna de PostgreSQL: cuenta, recorta y controla igual que la base, para que la API nunca deje pasar algo que un
/// CHECK o un varchar(n) rechazan (eso termina en un 500, y si antes se hizo algo externo, en un estado a medias).
///
/// - PostgreSQL mide en CARACTERES (puntos de codigo Unicode): `char_length('🙂')` es 1. .NET mide en unidades UTF-16: `"🙂".Length` es 2.
///   Un emoji u otro caracter fuera del plano basico ocupa dos unidades, asi que `.Length` sobreestima y un minimo (por ejemplo "3 o mas")
///   pasaria en la API y fallaria en la base. Por eso todo largo de texto que se guarda se mide con <see cref="Length"/>.
/// - PostgreSQL no admite el caracter NUL (U+0000) en un texto ni una unidad UTF-16 suelta (un "surrogate" sin su par), que no es UTF-8
///   valido: guardar cualquiera de los dos lanza una excepcion en el commit. <see cref="IsSafe"/> los detecta antes de guardar.
public static class PgText
{
    /// Cantidad de caracteres como los cuenta PostgreSQL (`char_length`): una pareja de unidades UTF-16 (emoji, etc.) cuenta como uno.
    public static int Length(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var n = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
            n++;
        }
        return n;
    }

    /// true si la base puede guardar el texto: sin NUL, sin caracteres de control que no sean espacios (tabulacion, salto de linea)
    /// y sin unidades UTF-16 sueltas. null o vacio es seguro (lo que falte lo controla cada regla).
    public static bool IsSafe(string? text)
    {
        if (string.IsNullOrEmpty(text)) return true;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
                else return false;
            }
            else if (char.IsLowSurrogate(c) || c == '\0' || (char.IsControl(c) && !char.IsWhiteSpace(c))) return false;
        }
        return true;
    }

    /// Quita lo que la base no puede guardar (ver <see cref="IsSafe"/>). Para textos que vienen de un token y no se le piden al usuario:
    /// se limpian en vez de rechazarse. null devuelve "".
    public static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (IsSafe(text)) return text;
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) { sb.Append(c).Append(text[i + 1]); i++; }
            }
            else if (!char.IsLowSurrogate(c) && c != '\0' && !(char.IsControl(c) && !char.IsWhiteSpace(c))) sb.Append(c);
        }
        return sb.ToString();
    }

    /// Recorta a `maxLength` CARACTERES (como el varchar(n) de la base) sin partir una pareja de unidades UTF-16 por la mitad: recortar
    /// con `text[..n]` podria dejar una unidad suelta, que la base rechaza.
    public static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var count = 0;
        var i = 0;
        while (i < text.Length && count < maxLength)
        {
            i += char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            count++;
        }
        return i >= text.Length ? text : text[..i];
    }
}
