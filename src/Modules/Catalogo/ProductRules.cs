using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using MercadoYa.Shared;

namespace MercadoYa.Modules.Catalogo;

// ---- DTOs del ABM de productos (rol admin) ----
/// Alta: el stock inicial se registra tambien como StockMovement 'Inicial'.
public sealed record CreateProductRequest(string? Name, string? Description, long PriceCents, int CategoryId, string? ImageUrl, int InitialStock);
/// Edicion: el stock NO se edita aca (solo por PATCH .../stock, que deja registro). Active permite reactivar un producto dado de baja.
/// Version es la que devolvio la API al cargar el producto (AdminProductDto.Version): si el producto cambio desde entonces (otro admin
/// lo edito, lo dio de baja o lo reactivo), la edicion responde 409 y no pisa ese cambio. Sin Version gana la ultima edicion.
public sealed record UpdateProductRequest(string? Name, string? Description, long PriceCents, int CategoryId, string? ImageUrl, bool Active = true,
    string? Version = null);
/// Version: huella de los datos que edita el panel (ver ProductRules.Version). La web la devuelve al guardar.
public sealed record AdminProductDto(int Id, string Name, string Description, long PriceCents, int Stock, int CategoryId, string? ImageUrl, bool Active,
    string Version);

/// Reglas de validacion del producto (las mismas que los CHECK de 02-mercadoya-schema.sql). Funcion pura: se prueba con xUnit.
public static partial class ProductRules
{
    public const int MaxNameLength = 150;
    public const int MaxDescriptionLength = 2000;
    public const int MaxImageUrlLength = 500;
    public const long MaxPriceCents = 100_000_000_00;   // $ 100.000.000
    public const int MaxStock = 100_000;

    /// Devuelve los errores por campo (vacio si es valido), en el formato de ValidationProblem.
    /// Los largos se cuentan como la base (PgText.Length: un emoji es un caracter, no dos) y sobre el texto que se guarda, sin los
    /// espacios del principio y del final (ver Apply). Un texto con NUL u otro caracter de control que no sea un espacio (PgText.IsSafe)
    /// se rechaza: la base no guarda el NUL y el alta o la edicion respondian 500.
    public static Dictionary<string, string[]> Validate(string? name, string? description, long priceCents, int categoryId, string? imageUrl)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(name)) errors["name"] = ["El nombre es obligatorio."];
        else if (!PgText.IsSafe(name)) errors["name"] = ["El nombre no puede incluir caracteres de control."];
        else if (PgText.Length(name.Trim()) > MaxNameLength) errors["name"] = [$"El nombre admite hasta {MaxNameLength} caracteres."];

        if (!PgText.IsSafe(description)) errors["description"] = ["La descripción no puede incluir caracteres de control."];
        else if (PgText.Length(description?.Trim()) > MaxDescriptionLength) errors["description"] = [$"La descripción admite hasta {MaxDescriptionLength} caracteres."];
        if (priceCents <= 0) errors["priceCents"] = ["El precio debe ser mayor a 0."];
        else if (priceCents > MaxPriceCents) errors["priceCents"] = [$"El precio admite hasta $ {MaxPriceText}."];
        if (categoryId <= 0) errors["categoryId"] = ["La categoría es obligatoria."];

        if (!string.IsNullOrWhiteSpace(imageUrl))
        {
            var url = imageUrl.Trim();
            if (PgText.Length(url) > MaxImageUrlLength) errors["imageUrl"] = [$"La URL admite hasta {MaxImageUrlLength} caracteres."];
            else if (!PgText.IsSafe(url) || (!IsLocalImagePath(url) && !IsHttpUrl(url)))
                errors["imageUrl"] = [ImageUrlError];
        }
        return errors;
    }

    public const string ImageUrlError = "La imagen debe ser una URL http o https, o una ruta como /img/productos/yerba-mate-1-kg.svg.";

    /// Precio maximo en pesos con punto de miles, como lo muestra la web ("100.000.000"). Sin depender de la cultura del servidor.
    private static readonly string MaxPriceText =
        (MaxPriceCents / 100).ToString("#,0", new NumberFormatInfo { NumberGroupSeparator = ".", NumberGroupSizes = [3] });

    /// Version de los datos que edita el panel: nombre, descripcion, precio, categoria, imagen y si esta activo. La devuelve el admin
    /// con cada producto y la web la manda al guardar (concurrencia optimista entre admins: ver la edicion en CatalogoAdminEndpoints).
    /// No incluye el stock a proposito: cada venta lo cambia, y el admin que edita la descripcion recibiria 409 sin que nadie haya
    /// tocado lo que el edita (por eso tampoco sirve xmin, la version de la fila de PostgreSQL). Son los primeros 8 bytes de un
    /// SHA-256 en hexadecimal: misma entrada, misma version, en cualquier proceso.
    public static string Version(string name, string description, long priceCents, int categoryId, string? imageUrl, bool active)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new object?[] { name, description, priceCents, categoryId, imageUrl, active });
        return Convert.ToHexString(SHA256.HashData(data), 0, 8).ToLowerInvariant();
    }

    public static string Version(Product p) => Version(p.Name, p.Description, p.PriceCents, p.CategoryId, p.ImageUrl, p.Active);

    /// Imagen servida por la web desde web/public/img/productos/. El patron es cerrado a proposito: una sola carpeta,
    /// nombres en minuscula con guiones y extensiones de imagen. Asi no pasan "..", "//", barras invertidas ni "javascript:".
    [GeneratedRegex(@"^/img/productos/[a-z0-9]+(-[a-z0-9]+)*\.(svg|png|jpg|jpeg|webp)\z")]
    private static partial Regex LocalImagePath();

    public static bool IsLocalImagePath(string url) => LocalImagePath().IsMatch(url);

    /// URL absoluta http o https, escrita con "://" y sin espacios: lo mismo que exige el CHECK de Product.ImageUrl en la base
    /// ('^https?://\S+$'), asi lo que acepta la API nunca lo rechaza la base (Uri sola acepta, por ejemplo, "http:/x" o espacios).
    private static bool IsHttpUrl(string url) =>
        (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        && !url.Any(char.IsWhiteSpace)
        && Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    public static Dictionary<string, string[]> ValidateCreate(CreateProductRequest r)
    {
        var errors = Validate(r.Name, r.Description, r.PriceCents, r.CategoryId, r.ImageUrl);
        if (r.InitialStock < 0 || r.InitialStock > MaxStock) errors["initialStock"] = [$"El stock inicial debe estar entre 0 y {MaxStock}."];
        return errors;
    }

    /// Copia los campos editables ya normalizados (trim, URL vacia = null).
    public static void Apply(Product p, string? name, string? description, long priceCents, int categoryId, string? imageUrl)
    {
        p.Name = name!.Trim();
        p.Description = description?.Trim() ?? "";
        p.PriceCents = priceCents;
        p.CategoryId = categoryId;
        p.ImageUrl = string.IsNullOrWhiteSpace(imageUrl) ? null : imageUrl.Trim();
    }
}
