extern alias payments;

using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using payments::MercadoYa.Payments;
using MercadoYa.Payments.Grpc;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;
using PaymentsGrpc = MercadoYa.Payments.Grpc.Payments;

namespace MercadoYa.Tests;

/// Preparacion de Payments al arrancar (PaymentsWarmup): el primer cobro no paga la conexion a la base, el modelo de EF Core
/// ni la bajada de las claves de Keycloak. Keycloak se reemplaza por KeycloakDocs, que entrega los documentos que publica
/// (configuracion y claves) y puede estar caido o no contestar.
[Collection("payments-db")]
[Trait("Category", "Integracion")]
public sealed class PaymentsWarmupTests(PaymentsDbFixture pg) : IDisposable
{
    private readonly PaymentsHost _host = new(pg.ConnectionString);
    private readonly KeycloakDocs _keycloak = new();

    public void Dispose()
    {
        _host.Dispose();
        _keycloak.Dispose();
    }

    /// Payments completo con las claves de firma de _keycloak. attemptSeconds: tope de cada intento de preparacion.
    private WebApplicationFactory<PaymentsService> Start(int attemptSeconds = 10) =>
        _host.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
            {
                o.TokenValidationParameters.IssuerSigningKey = null;   // la firma se valida solo con las claves publicadas
                o.ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
                    KeycloakDocs.DiscoveryUrl, new OpenIdConnectConfigurationRetriever(), _keycloak);
            });
            s.AddSingleton(sp => new PaymentsWarmup(sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>(), sp.GetRequiredService<ILogger<PaymentsWarmup>>())
            {
                AttemptTimeout = TimeSpan.FromSeconds(attemptSeconds),
                RetryDelay = TimeSpan.FromMilliseconds(100),
            });
        }));

    private static async Task<(HttpStatusCode Status, string Warmup)> ReadyAsync(WebApplicationFactory<PaymentsService> app)
    {
        var r = await app.CreateClient().GetAsync("/health/ready");
        var checks = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.GetProperty("checks").EnumerateArray();
        return (r.StatusCode, checks.Single(c => c.GetProperty("name").GetString() == "payments-warmup").GetProperty("status").GetString()!);
    }

    private int Count(string text) => _host.Logs.Events.Count(e => CapturingSink.Text(e).Contains(text));

    private async Task<int> RecordsAsync()
    {
        await using var db = pg.NewContext();
        return await db.Payments.CountAsync();
    }

    [Fact]
    public async Task Al_arrancar_queda_listo_y_no_deja_registros_de_pago()
    {
        var before = await RecordsAsync();

        using var app = Start();

        Assert.Equal((HttpStatusCode.OK, "Healthy"), await ReadyAsync(app));
        Assert.Equal(1, Count("Servicio de pagos preparado"));
        Assert.Equal(before, await RecordsAsync());
    }

    [Fact]
    public void Se_prepara_antes_de_que_el_servidor_empiece_a_escuchar()
    {
        using var app = Start();

        var order = app.Services.GetServices<IHostedService>().Select(s => s.GetType().Name).ToList();

        Assert.Contains("GenericWebHostService", order);
        Assert.InRange(order.IndexOf(nameof(PaymentsWarmup)), 0, order.IndexOf("GenericWebHostService") - 1);
    }

    [Fact]
    public async Task El_primer_cobro_usa_las_claves_que_ya_se_bajaron_al_arrancar()
    {
        using var app = Start();
        _ = app.Server;
        Assert.Equal(2, _keycloak.Requests);   // configuracion y claves
        _keycloak.Mode = KeycloakMode.Down;    // si el cobro las pidiera de nuevo, fallaria

        var client = new PaymentsGrpc.PaymentsClient(GrpcChannel.ForAddress(app.Server.BaseAddress,
            new GrpcChannelOptions { HttpHandler = app.Server.CreateHandler() }));
        var reply = await client.ChargeOrderAsync(new ChargeOrderRequest { OrderId = Guid.NewGuid().ToString(), AmountCents = 1000 },
            new Metadata { { "Authorization", $"Bearer {_keycloak.WorkerToken()}" } });

        Assert.Equal(PaymentStatus.Aprobado, reply.Status);
        Assert.Equal(2, _keycloak.Requests);
    }

    [Theory]
    [InlineData(KeycloakMode.Down)]
    [InlineData(KeycloakMode.Hanging)]   // acepta la conexion y no contesta: el arranque espera solo el tope del intento
    public async Task Sin_Keycloak_arranca_sin_estar_listo_y_se_prepara_solo_cuando_vuelve(KeycloakMode mode)
    {
        _keycloak.Mode = mode;

        using var app = Start(attemptSeconds: 3);

        Assert.Equal(HttpStatusCode.OK, (await app.CreateClient().GetAsync("/health/live")).StatusCode);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "Unhealthy"), await ReadyAsync(app));
        Assert.True(Count("No se pudo preparar \"las claves de Keycloak\"") >= 1);

        _keycloak.Mode = KeycloakMode.Up;

        for (var sw = Stopwatch.StartNew(); (await ReadyAsync(app)).Status != HttpStatusCode.OK; await Task.Delay(50))
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), "No se preparo despues de que volvio Keycloak.");
        Assert.Equal(1, Count("Servicio de pagos preparado"));
    }

    [Fact]
    public async Task Sin_la_base_arranca_sin_estar_listo()
    {
        using var down = new PaymentsHost("Host=127.0.0.1;Port=1;Database=payments;Username=x;Password=x;Timeout=2");

        Assert.Equal(HttpStatusCode.OK, (await down.CreateClient().GetAsync("/health/live")).StatusCode);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "Unhealthy"), await ReadyAsync(down));
        Assert.Contains(down.Logs.Events, e => CapturingSink.Text(e).Contains("No se pudo preparar \"la base de pagos\""));
    }
}

public enum KeycloakMode { Up, Down, Hanging }

/// Los dos documentos que publica Keycloak para validar tokens, con una clave RSA del test. Cuenta cuantas veces se piden.
internal sealed class KeycloakDocs : IDocumentRetriever, IDisposable
{
    public const string DiscoveryUrl = "http://keycloak.test/.well-known/openid-configuration";
    private const string JwksUrl = "http://keycloak.test/certs";
    private readonly RSA _rsa = RSA.Create(2048);
    private int _requests;

    public volatile KeycloakMode Mode = KeycloakMode.Up;
    public int Requests => Volatile.Read(ref _requests);

    public async Task<string> GetDocumentAsync(string address, CancellationToken cancel)
    {
        if (Mode == KeycloakMode.Down) throw new HttpRequestException("Keycloak no responde");
        if (Mode == KeycloakMode.Hanging)
        {
            // Como un HttpClient esperando la respuesta: ConfigurationManager no le pasa la cancelacion de quien llama.
            while (Mode == KeycloakMode.Hanging) await Task.Delay(20, CancellationToken.None);
            throw new TimeoutException("Keycloak no contesto a tiempo");
        }
        Interlocked.Increment(ref _requests);
        if (address == DiscoveryUrl) return JsonSerializer.Serialize(new { issuer = PaymentsHost.Issuer, jwks_uri = JwksUrl });
        var p = _rsa.ExportParameters(includePrivateParameters: false);
        return JsonSerializer.Serialize(new
        {
            keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = "test", n = Base64UrlEncoder.Encode(p.Modulus), e = Base64UrlEncoder.Encode(p.Exponent) } },
        });
    }

    public string WorkerToken() => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = PaymentsHost.Issuer,
        Audience = PaymentsHost.Audience,
        Expires = DateTime.UtcNow.AddMinutes(5),
        Claims = new Dictionary<string, object> { ["azp"] = "orders-worker", ["sub"] = Guid.NewGuid().ToString() },
        SigningCredentials = new SigningCredentials(new RsaSecurityKey(_rsa) { KeyId = "test" }, SecurityAlgorithms.RsaSha256),
    });

    public void Dispose() => _rsa.Dispose();
}
