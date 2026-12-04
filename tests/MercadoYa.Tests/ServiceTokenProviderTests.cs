using System.Diagnostics;
using System.Net;
using System.Text;
using MercadoYa.Api;
using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MercadoYa.Tests;

/// Reintentos del token de servicio (hallazgo 2 de componentes-spof-cap.md) y configuracion sin secreto por defecto
/// (hallazgo H2 de revision-secretos.md).
public class ServiceTokenProviderTests
{
    private const string Secret = "secreto-de-prueba";

    // ---- dobles de prueba ----
    private delegate Task<HttpResponseMessage> Step(CancellationToken ct);

    /// Keycloak falso: cada pedido de token ejecuta el siguiente paso del guion; el ultimo se repite.
    private sealed class ScriptedKeycloak(params Step[] steps) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            steps[Math.Min(Calls++, steps.Length - 1)](ct);
    }

    private sealed class Factory(HttpMessageHandler handler, TimeSpan? timeout = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = timeout ?? TimeSpan.FromSeconds(100) };
    }

    /// Logger que guarda los mensajes ya armados, para revisar que no aparezca el secreto.
    private sealed class ListLogger : ILogger<ServiceTokenProvider>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static Step Ok(string token = "tok") => _ => Task.FromResult(Json(HttpStatusCode.OK, $$"""{"access_token":"{{token}}","expires_in":300}"""));

    private static Step Status(HttpStatusCode code, string? error = null, string? description = null) => _ => Task.FromResult(error is null
        ? new HttpResponseMessage(code)
        : Json(code, description is null ? $$"""{"error":"{{error}}"}""" : $$"""{"error":"{{error}}","error_description":"{{description}}"}"""));

    private static Step Fails(Exception ex) => _ => Task.FromException<HttpResponseMessage>(ex);

    private static readonly Step Hangs = async ct =>
    {
        await Task.Delay(Timeout.Infinite, ct);
        throw new UnreachableException();
    };

    /// Sin esperas entre intentos, para que los tests no duerman.
    private static readonly ServiceTokenOptions Opts = new("http://kc/token", "orders-worker", Secret) { RetryDelays = [TimeSpan.Zero, TimeSpan.Zero] };

    private static ServiceTokenProvider Provider(ScriptedKeycloak kc, ListLogger? logger = null, TimeSpan? timeout = null) =>
        new(new Factory(kc, timeout), Opts, TimeProvider.System, logger);

    // ---- reintentos ----
    [Theory]
    // Las dos respuestas de Keycloak 26 cuando usa una conexion a PostgreSQL ya cerrada (reproducidas el 04/12 reiniciando PostgreSQL):
    [InlineData(HttpStatusCode.BadRequest, "unauthorized_client", "Unexpected error when authenticating client")]   // falla al buscar el client
    [InlineData(HttpStatusCode.InternalServerError, "unknown_error", "For more on this error consult the server log.")]   // falla al buscar el realm
    [InlineData(HttpStatusCode.BadRequest, "unknown_error", null)]
    [InlineData(HttpStatusCode.BadRequest, null, null)]              // 400 sin cuerpo OAuth
    [InlineData(HttpStatusCode.BadGateway, null, null)]
    [InlineData(HttpStatusCode.ServiceUnavailable, null, null)]
    [InlineData(HttpStatusCode.RequestTimeout, null, null)]
    [InlineData(HttpStatusCode.TooManyRequests, null, null)]
    public async Task Un_error_pasajero_de_Keycloak_se_reintenta_y_entrega_el_token(HttpStatusCode code, string? error, string? description)
    {
        var kc = new ScriptedKeycloak(Status(code, error, description), Ok("tok-bueno"));
        Assert.Equal("tok-bueno", await Provider(kc).GetTokenAsync(default));
        Assert.Equal(2, kc.Calls);
    }

    [Fact]
    public async Task La_falla_de_Keycloak_al_volver_PostgreSQL_se_reintenta_sin_culpar_al_secreto()
    {
        // Hallazgo 2 de componentes-spof-cap.md: el primer token despues de reiniciar PostgreSQL. Antes el pedido quedaba
        // Rechazado (StockNoDisponible) y el log pedia revisar el secreto.
        var kc = new ScriptedKeycloak(Status(HttpStatusCode.BadRequest, "unauthorized_client", "Unexpected error when authenticating client"), Ok());
        var logger = new ListLogger();

        Assert.Equal("tok", await Provider(kc, logger).GetTokenAsync(default));

        var log = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, log.Level);
        Assert.Contains("400 unauthorized_client (Unexpected error when authenticating client)", log.Message);
        Assert.DoesNotContain("ClientSecret", log.Message);
    }

    [Fact]
    public async Task Una_caida_de_red_se_reintenta()
    {
        var kc = new ScriptedKeycloak(Fails(new HttpRequestException("Connection refused")), Ok());
        Assert.Equal("tok", await Provider(kc).GetTokenAsync(default));
        Assert.Equal(2, kc.Calls);
    }

    [Fact]
    public async Task Si_Keycloak_no_contesta_a_tiempo_se_corta_y_se_reintenta()
    {
        var kc = new ScriptedKeycloak(Hangs, Ok());
        var watch = Stopwatch.StartNew();
        Assert.Equal("tok", await Provider(kc, timeout: TimeSpan.FromMilliseconds(200)).GetTokenAsync(default));
        Assert.Equal(2, kc.Calls);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"tardo {watch.Elapsed}");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "unauthorized_client", "Invalid client or Invalid client credentials")]   // secreto incorrecto (Keycloak 26)
    [InlineData(HttpStatusCode.BadRequest, "unauthorized_client", "Client credentials setup required")]   // mismo codigo que la falla interna
    [InlineData(HttpStatusCode.Unauthorized, "invalid_client")]
    [InlineData(HttpStatusCode.BadRequest, "invalid_client")]
    [InlineData(HttpStatusCode.BadRequest, "invalid_request")]
    [InlineData(HttpStatusCode.BadRequest, "invalid_grant")]
    [InlineData(HttpStatusCode.BadRequest, "unauthorized_client")]
    [InlineData(HttpStatusCode.BadRequest, "unsupported_grant_type")]
    [InlineData(HttpStatusCode.BadRequest, "invalid_scope")]
    [InlineData(HttpStatusCode.NotFound, "Realm does not exist")]   // TokenUrl de otro realm
    [InlineData(HttpStatusCode.Forbidden, null)]
    public async Task Un_error_de_configuracion_no_se_reintenta_y_dice_que_revisar(HttpStatusCode code, string? error,
        string description = "detalle de Keycloak")
    {
        var kc = new ScriptedKeycloak(Status(code, error, description), Ok());
        var logger = new ListLogger();

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Provider(kc, logger).GetTokenAsync(default));

        Assert.Equal(1, kc.Calls);
        Assert.Equal(code, ex.StatusCode);
        Assert.False(TransientFaults.IsTransient(ex));   // Polly tampoco lo reintenta
        Assert.Contains("Keycloak:ClientSecret", ex.Message);
        if (error is not null) Assert.Contains(error, ex.Message);
        Assert.DoesNotContain(Secret, ex.Message);
        var log = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, log.Level);
        Assert.DoesNotContain(Secret, log.Message);
    }

    [Fact]
    public async Task Tras_tres_intentos_fallidos_lanza_un_503_que_Polly_toma_como_transitorio()
    {
        var kc = new ScriptedKeycloak(Status(HttpStatusCode.BadRequest, "unknown_error", "unknown_error"));
        var logger = new ListLogger();

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Provider(kc, logger).GetTokenAsync(default));

        Assert.Equal(3, kc.Calls);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
        Assert.True(TransientFaults.IsTransient(ex));   // el worker la reintenta y cuenta para el circuit breaker
        Assert.Contains("3 intentos", ex.Message);
        Assert.Contains("400 unknown_error", ex.Message);
        Assert.Equal(2, logger.Entries.Count(e => e.Level == LogLevel.Warning));   // un aviso por cada reintento
        Assert.All(logger.Entries, e => Assert.DoesNotContain(Secret, e.Message));
    }

    [Fact]
    public async Task Tras_tres_caidas_de_red_conserva_la_causa()
    {
        var refused = new HttpRequestException("Connection refused");
        var kc = new ScriptedKeycloak(Fails(refused));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Provider(kc).GetTokenAsync(default));

        Assert.Equal(3, kc.Calls);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
        Assert.Same(refused, ex.InnerException);
    }

    [Fact]
    public async Task Si_el_llamador_cancela_no_se_reintenta()
    {
        var kc = new ScriptedKeycloak(Hangs, Ok());
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));   // como el timeout de 5 s de Polly

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Provider(kc).GetTokenAsync(cts.Token));
        Assert.Equal(1, kc.Calls);
    }

    [Fact]
    public async Task El_token_conseguido_al_reintentar_queda_en_cache()
    {
        var kc = new ScriptedKeycloak(Status(HttpStatusCode.ServiceUnavailable), Ok("tok-1"), Ok("tok-2"));
        var provider = Provider(kc);

        Assert.Equal("tok-1", await provider.GetTokenAsync(default));
        Assert.Equal("tok-1", await provider.GetTokenAsync(default));
        Assert.Equal(2, kc.Calls);
    }

    [Fact]
    public async Task Despues_de_un_fallo_el_siguiente_pedido_vuelve_a_intentar()
    {
        // Keycloak caido durante todo el primer pedido (3 intentos); vuelve y el pedido siguiente anda.
        var kc = new ScriptedKeycloak(Status(HttpStatusCode.ServiceUnavailable), Status(HttpStatusCode.ServiceUnavailable),
            Status(HttpStatusCode.ServiceUnavailable), Ok("tok-vuelta"));
        var provider = Provider(kc);

        await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetTokenAsync(default));
        Assert.Equal("tok-vuelta", await provider.GetTokenAsync(default));
        Assert.Equal(4, kc.Calls);
    }

    [Fact]
    public void Por_defecto_espera_200_y_500_ms_entre_intentos()
    {
        var options = new ServiceTokenOptions("http://kc/token", "orders-worker", Secret);
        Assert.Equal(new[] { TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(500) }, options.RetryDelays);
    }

    [Fact]
    public void ToString_de_las_opciones_no_muestra_el_secreto()
    {
        var text = Opts.ToString();
        Assert.DoesNotContain(Secret, text);
        Assert.Contains("ClientSecret = ***", text);
        Assert.Contains("orders-worker", text);
    }

    // ---- configuracion: sin secreto por defecto ----
    private static IConfiguration Config(string? secret = Secret, string? tokenUrl = null, string? authority = "http://kc:8080/realms/mercadoya",
        string? clientId = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Api:BaseUrl"] = "http://api.test",
            ["Payments:GrpcUrl"] = "http://payments.test",
            ["Keycloak:Authority"] = authority,
            ["Keycloak:TokenUrl"] = tokenUrl,
            ["Keycloak:ClientId"] = clientId,
            ["Keycloak:ClientSecret"] = secret,
        }).Build();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Sin_secreto_el_worker_no_arranca(string? secret)
    {
        // Lo mismo que hace el Program.cs del worker: si falta el secreto, falla al registrar los servicios.
        var stock = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddLogging().AddStockHttpClient(Config(secret), resilient: true));
        var pagos = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddLogging().AddGrpcPaymentGateway(Config(secret)));

        Assert.Contains("Falta Keycloak:ClientSecret", stock.Message);
        Assert.Contains("Falta Keycloak:ClientSecret", pagos.Message);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(null, "")]
    [InlineData("/realms/mercadoya/protocol/openid-connect/token", null)]   // relativa
    [InlineData("ftp://kc/token", null)]
    public void Sin_una_URL_absoluta_de_Keycloak_no_arranca(string? tokenUrl, string? authority)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ServiceTokenOptions.From(Config(tokenUrl: tokenUrl, authority: authority)));
        Assert.Contains("Keycloak:TokenUrl", ex.Message);
    }

    [Fact]
    public void Arma_la_URL_del_token_desde_Authority_y_usa_orders_worker_por_defecto()
    {
        var options = ServiceTokenOptions.From(Config(authority: "http://localhost:8081/realms/mercadoya/"));

        Assert.Equal("http://localhost:8081/realms/mercadoya/protocol/openid-connect/token", options.TokenUrl);
        Assert.Equal(KeycloakClients.OrdersWorker, options.ClientId);
        Assert.Equal(Secret, options.ClientSecret);
    }

    [Fact]
    public void TokenUrl_tiene_prioridad_sobre_Authority()
    {
        var options = ServiceTokenOptions.From(Config(tokenUrl: "http://keycloak:8080/realms/mercadoya/protocol/openid-connect/token", clientId: "otro"));
        Assert.Equal(("http://keycloak:8080/realms/mercadoya/protocol/openid-connect/token", "otro"), (options.TokenUrl, options.ClientId));
    }

    [Fact]
    public void El_cliente_HTTP_del_token_corta_a_los_3_segundos()
    {
        using var sp = new ServiceCollection().AddServiceTokenProvider(Config()).BuildServiceProvider();
        var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(ServiceTokenProvider.HttpClientName);

        Assert.Equal(TimeSpan.FromSeconds(3), http.Timeout);
        Assert.NotNull(sp.GetRequiredService<ServiceTokenProvider>());
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public void La_api_no_arranca_sin_el_secreto(string environment)
    {
        // Los appsettings de la API no traen el secreto: con dotnet run llega desde launchSettings.json y en Docker, del compose.
        using var api = new WebApplicationFactory<CatalogProductLookup>().WithWebHostBuilder(b => b.UseEnvironment(environment));

        var ex = Assert.ThrowsAny<Exception>(() => api.CreateClient());
        Assert.Contains("Falta Keycloak:ClientSecret", ex.ToString());
    }
}
