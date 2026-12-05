using System.Text.RegularExpressions;
using MercadoYa.Shared;

namespace MercadoYa.Modules.Pedidos;

/// Forma de entrega del pedido: Retiro en el local (no lleva direccion) o Envio a domicilio (la direccion es obligatoria).
public enum DeliveryMethod { Retiro, Envio }

/// Datos de entrega y contacto que el cliente indica al comprar. Ya validados y normalizados (sin espacios sobrantes).
/// Los limites y los formatos son los mismos que los CHECK de la tabla pedidos."Order": si la API deja pasar algo que la tabla
/// rechaza, el pedido fallaria con un 500; por eso las dos capas validan lo mismo y los tests lo comprueban.
public sealed record DeliveryInfo(DeliveryMethod Method, string? Address, string Phone, string Email)
{
    public const int MinAddressLength = 5;
    public const int MaxAddressLength = 200;
    public const int MaxPhoneLength = 30;
    public const int MinPhoneDigits = 8;
    public const int MaxPhoneDigits = 15;
    public const int MaxEmailLength = 150;

    /// Solo digitos, espacios, guiones y parentesis; el "+" unicamente al principio (telefonos internacionales).
    private static readonly Regex PhoneChars = new(@"^\+?[0-9 ()\-]+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    /// Forma minima de un email: algo@dominio.ext, sin espacios. Verificarlo de verdad exigiria mandar un mail.
    private static readonly Regex EmailShape = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// Acepta el nombre de la forma de entrega sin distinguir mayusculas; rechaza numeros y valores desconocidos.
    public static bool TryParseMethod(string? text, out DeliveryMethod method)
    {
        method = default;
        var t = text?.Trim();
        return !string.IsNullOrEmpty(t) && !int.TryParse(t, out _) && Enum.TryParse(t, ignoreCase: true, out method) && Enum.IsDefined(method);
    }

    /// Valida los cuatro campos del pedido. Devuelve null y el primer error encontrado (en el orden en que se piden), o los datos
    /// normalizados. Con Retiro se ignora la direccion: se guarda vacia.
    public static DeliveryInfo? Parse(string? method, string? address, string? phone, string? email, out string? error)
    {
        error = null;
        if (!TryParseMethod(method, out var m))
        {
            error = "Indicá la forma de entrega: Retiro (en el local) o Envio (a domicilio).";
            return null;
        }

        string? cleanAddress = null;
        if (m == DeliveryMethod.Envio)
        {
            cleanAddress = address?.Trim();
            // Los largos se miden como la base (caracteres, no unidades UTF-16): "🏠🏠🏠" tiene 3 caracteres aunque .Length diga 6.
            if (string.IsNullOrEmpty(cleanAddress) || !PgText.IsSafe(cleanAddress)
                || PgText.Length(cleanAddress) < MinAddressLength || PgText.Length(cleanAddress) > MaxAddressLength)
            {
                error = $"Para el envío hay que indicar la dirección de entrega ({MinAddressLength} a {MaxAddressLength} caracteres).";
                return null;
            }
        }

        var cleanPhone = phone?.Trim() ?? "";
        var digits = cleanPhone.Count(char.IsAsciiDigit);
        if (PgText.Length(cleanPhone) > MaxPhoneLength || !PhoneChars.IsMatch(cleanPhone) || digits < MinPhoneDigits || digits > MaxPhoneDigits)
        {
            error = $"Indicá un teléfono de contacto válido ({MinPhoneDigits} a {MaxPhoneDigits} dígitos; se admiten espacios, guiones, paréntesis y un + inicial).";
            return null;
        }

        var cleanEmail = email?.Trim() ?? "";
        if (!PgText.IsSafe(cleanEmail) || PgText.Length(cleanEmail) > MaxEmailLength || !EmailShape.IsMatch(cleanEmail))
        {
            error = $"Indicá un email de contacto válido (por ejemplo nombre@dominio.com, hasta {MaxEmailLength} caracteres).";
            return null;
        }

        return new DeliveryInfo(m, cleanAddress, cleanPhone, cleanEmail);
    }

    /// El pedido ya guardado tiene estos mismos datos (el email se compara sin distinguir mayusculas).
    public bool Matches(Order o) =>
        o.DeliveryMethod == Method && string.Equals(o.DeliveryAddress, Address, StringComparison.Ordinal)
        && string.Equals(o.ContactPhone, Phone, StringComparison.Ordinal) && string.Equals(o.ContactEmail, Email, StringComparison.OrdinalIgnoreCase);
}
