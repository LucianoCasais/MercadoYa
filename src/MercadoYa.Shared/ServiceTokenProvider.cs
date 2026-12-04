using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MercadoYa.Shared;

/// Datos del client de servicio de Keycloak (client credentials). Salen de la configuracion: ver From.
public sealed record ServiceTokenOptions(string TokenUrl, string ClientId, string ClientSecret)
{
    /// Espera antes de cada reintento de un pedido de token que fallo por algo pasajero: 3 intentos en total.
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = [TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(500)];

    /// Lee Keycloak:TokenUrl (o {Keycloak:Authority}/protocol/openid-connect/token), Keycloak:ClientId (orders-worker por
    /// defecto) y Keycloak:ClientSecret. Sin secreto o sin URL lanza InvalidOperationException: la api y el worker no arrancan.
    /// El codigo no trae un secreto por defecto: en Docker llega por variable de entorno (docker-compose.yml) y con dotnet run,
    /// desde el perfil de Properties/launchSettings.json, que no se publica ni entra en la imagen.
    public static ServiceTokenOptions From(IConfiguration config)
    {
        var kc = config.GetSection("Keycloak");
        var secret = kc["ClientSecret"];
        if (string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("Falta Keycloak:ClientSecret, el secreto del client orders-worker " +
                "(en Docker, la variable Keycloak__ClientSecret; con dotnet run, el perfil de Properties/launchSettings.json).");

        var url = !string.IsNullOrWhiteSpace(kc["TokenUrl"]) ? kc["TokenUrl"]
            : !string.IsNullOrWhiteSpace(kc["Authority"]) ? $"{kc["Authority"]!.TrimEnd('/')}/protocol/openid-connect/token"
            : null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("Falta Keycloak:TokenUrl o Keycloak:Authority, la URL absoluta del realm de Keycloak.");

        var clientId = string.IsNullOrWhiteSpace(kc["ClientId"]) ? KeycloakClients.OrdersWorker : kc["ClientId"]!;
        return new ServiceTokenOptions(url, clientId, secret);
    }

    // ToString() no muestra el secreto: loguear las opciones no lo expone.
    private bool PrintMembers(StringBuilder b)
    {
        b.Append($"TokenUrl = {TokenUrl}, ClientId = {ClientId}, ClientSecret = ***");
        return true;
    }
}

/// Obtiene (y guarda en memoria hasta poco antes de que venza) el token de servicio del client `orders-worker`.
/// Lo usan los clientes de stock (HTTP) y de pagos (gRPC), en el worker y en la api. Es singleton: el cache vive en esta instancia.
///
/// Un pedido que falla por algo pasajero se repite hasta 3 veces en total (ver ServiceTokenOptions.RetryDelays):
/// - sin respuesta: red, conexion rechazada o mas de RequestTimeout;
/// - 5xx, 408 o 429;
/// - una falla interna de Keycloak al autenticar el client: 400 unauthorized_client "Unexpected error when authenticating client"
///   (ver KeycloakInternalError). Asi responde Keycloak si usa una conexion a PostgreSQL que ya estaba cerrada (el 29/11, y
///   reproducido el 04/12 reiniciando PostgreSQL); si lo que falla es la busqueda del realm, responde 500 unknown_error. El
///   pedido siguiente anda: Keycloak descarta la conexion cerrada;
/// - 400 sin uno de los errores OAuth que dependen del client (ver DefinitiveErrors).
/// Si se agotan los intentos, lanza HttpRequestException con 503: Polly (TransientFaults) la toma como transitoria.
/// Un error que depende de la configuracion (secreto incorrecto, client inexistente...) no se reintenta: se lanza con el
/// codigo y el error OAuth de Keycloak, para que el log diga que revisar.
public sealed class ServiceTokenProvider(IHttpClientFactory httpFactory, ServiceTokenOptions options, TimeProvider clock,
    ILogger<ServiceTokenProvider>? logger = null)
{
    public const string HttpClientName = "keycloak-token";

    /// Deadline de cada pedido de token. Es menor que los 5 s por intento de Polly: si Keycloak no contesta, queda tiempo
    /// para reintentar dentro del mismo intento. Keycloak responde en unos 10 ms.
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(30);   // se renueva un poco antes de que venza

    /// Errores OAuth (RFC 6749, seccion 5.2) que dependen de la configuracion del client: repetir el pedido da lo mismo.
    private static readonly HashSet<string> DefinitiveErrors =
        ["invalid_request", "invalid_client", "invalid_grant", "unauthorized_client", "unsupported_grant_type", "invalid_scope"];

    /// Comienzo de la descripcion con que Keycloak responde una falla interna al autenticar el client (por ejemplo, su base no
    /// respondio). Llega con el codigo unauthorized_client, el mismo de un client mal configurado: lo que la distingue es esta
    /// descripcion. Un secreto incorrecto responde 401 "Invalid client or Invalid client credentials".
    private const string KeycloakInternalError = "Unexpected error";

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expiresAt;

    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (IsValid()) return _token!;
        await _gate.WaitAsync(ct);
        try
        {
            if (IsValid()) return _token!;   // otro hilo ya lo renovo mientras esperaba
            for (var attempt = 1; ; attempt++)
            {
                string problem;
                Exception? cause = null;
                try
                {
                    using var res = await RequestAsync(ct);
                    if (res.IsSuccessStatusCode) return await StoreAsync(res, ct);

                    var error = await OAuthError.ReadAsync(res, ct);
                    problem = $"{(int)res.StatusCode} {error}";
                    if (!IsTransient(res.StatusCode, error.Code, error.Description))
                    {
                        _logger.LogError("Keycloak rechazo el token de servicio de {ClientId}: {Problem}", options.ClientId, problem);
                        throw new HttpRequestException($"Keycloak rechazo el token de servicio de {options.ClientId}: {problem}. " +
                            "Revisar Keycloak:ClientId y Keycloak:ClientSecret.", null, res.StatusCode);
                    }
                }
                catch (HttpRequestException ex) when (ex.StatusCode is null)   // sin respuesta: red, DNS, conexion rechazada
                {
                    (problem, cause) = (ex.Message, ex);
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)   // timeout del HttpClient
                {
                    (problem, cause) = ($"sin respuesta en {RequestTimeout.TotalSeconds} s", ex);
                }

                if (attempt > options.RetryDelays.Count)
                    throw new HttpRequestException($"Keycloak no entrego el token de servicio de {options.ClientId} en {attempt} intentos " +
                        $"(ultimo error: {problem}).", cause, HttpStatusCode.ServiceUnavailable);

                var delay = options.RetryDelays[attempt - 1];
                _logger.LogWarning("Keycloak no entrego el token de servicio (intento {Attempt}: {Problem}); se reintenta en {Delay} ms",
                    attempt, problem, (int)delay.TotalMilliseconds);
                await Task.Delay(delay, clock, ct);
            }
        }
        finally { _gate.Release(); }
    }

    /// Que respuestas de Keycloak vale la pena repetir (ver el comentario de la clase).
    public static bool IsTransient(HttpStatusCode status, string? oauthError, string? description = null) =>
        (int)status >= 500 || status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
        || description?.StartsWith(KeycloakInternalError, StringComparison.OrdinalIgnoreCase) == true
        || (status == HttpStatusCode.BadRequest && (oauthError is null || !DefinitiveErrors.Contains(oauthError)));

    private async Task<HttpResponseMessage> RequestAsync(CancellationToken ct)
    {
        using var http = httpFactory.CreateClient(HttpClientName);
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = options.ClientId,
            ["client_secret"] = options.ClientSecret,
        });
        return await http.PostAsync(options.TokenUrl, body, ct);
    }

    private async Task<string> StoreAsync(HttpResponseMessage res, CancellationToken ct)
    {
        using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var token = doc.RootElement.GetProperty("access_token").GetString()
                    ?? throw new InvalidOperationException("Keycloak no devolvio access_token.");
        var seconds = doc.RootElement.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 60;
        _expiresAt = clock.GetUtcNow().AddSeconds(seconds) - Margin;
        return _token = token;
    }

    private bool IsValid() => _token is not null && clock.GetUtcNow() < _expiresAt;

    /// Cuerpo de error de Keycloak: {"error":"unauthorized_client","error_description":"Invalid client or Invalid client credentials"}.
    private sealed record OAuthError(string? Code, string? Description)
    {
        public static async Task<OAuthError> ReadAsync(HttpResponseMessage res, CancellationToken ct)
        {
            try
            {
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
                return new OAuthError(Text(doc.RootElement, "error"), Text(doc.RootElement, "error_description"));
            }
            catch (JsonException) { return new OAuthError(null, null); }   // sin cuerpo o sin JSON (por ejemplo un proxy)

            static string? Text(JsonElement root, string name) =>
                root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString() is { Length: > 200 } s ? s[..200] : v.GetString()
                    : null;
        }

        public override string ToString() => (Code, Description) switch
        {
            (null, _) => "sin error OAuth",
            (_, null or "") => Code!,
            _ => $"{Code} ({Description})",
        };
    }
}

public static class ServiceTokenExtensions
{
    /// Registra el ServiceTokenProvider. Valida la configuracion al registrarse (ver ServiceTokenOptions.From): si falta el
    /// secreto o la URL de Keycloak, la api y el worker fallan al arrancar y no recien al pedir el primer token.
    public static IServiceCollection AddServiceTokenProvider(this IServiceCollection services, IConfiguration config)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(ServiceTokenOptions.From(config));
        services.AddHttpClient(ServiceTokenProvider.HttpClientName, c => c.Timeout = ServiceTokenProvider.RequestTimeout);
        services.TryAddSingleton<ServiceTokenProvider>();
        return services;
    }
}
