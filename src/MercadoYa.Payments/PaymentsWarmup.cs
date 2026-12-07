using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace MercadoYa.Payments;

/// Prepara el servicio al arrancar, para que el primer cobro no pague ese costo. Sin esto la primera llamada armaba el modelo
/// de EF Core, abria la conexion a la base y bajaba las claves de Keycloak: tardaba segundos y, si pasaba el timeout por
/// intento del worker (5 s), abria el circuit breaker.
/// - El primer intento corre antes de que Kestrel empiece a escuchar (los IHostedService arrancan antes que el servidor).
/// - Si la base o Keycloak no responden, el servicio arranca igual, sin estar listo (/health/ready responde 503), y la
///   preparacion se repite en segundo plano hasta que sale bien.
/// - No deja registros: lo que escribe en la base va en una transaccion que se deshace.
public sealed class PaymentsWarmup(IServiceScopeFactory scopes, IOptionsMonitor<JwtBearerOptions> jwt, ILogger<PaymentsWarmup> logger)
    : BackgroundService, IHealthCheck
{
    /// Tope de cada intento: con una dependencia que no contesta, el arranque no se demora mas que esto.
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(3);

    private volatile bool _prepared;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!await TryPrepareAsync(cancellationToken)) await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        do await Task.Delay(RetryDelay, stoppingToken);
        while (!await TryPrepareAsync(stoppingToken));
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(_prepared ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("El servicio todavia se esta preparando."));

    private async Task<bool> TryPrepareAsync(CancellationToken ct)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(AttemptTimeout);
        var started = TimeProvider.System.GetTimestamp();
        var step = "la base de pagos";
        try
        {
            await PrepareDatabaseAsync(attempt.Token);
            step = "las claves de Keycloak";
            await PrepareSigningKeysAsync(attempt.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Solo la causa: el mensaje completo de la libreria de tokens trae el stack entero, y esto se repite en cada intento.
            logger.LogWarning("No se pudo preparar {Step}, se reintenta en {RetrySeconds} s: {Error}",
                step, RetryDelay.TotalSeconds, ex.GetBaseException().Message);
            return false;
        }
        _prepared = true;
        logger.LogInformation("Servicio de pagos preparado en {Elapsed:0} ms", TimeProvider.System.GetElapsedTime(started).TotalMilliseconds);
        return true;
    }

    /// Las mismas consultas que un cobro y una devolucion (buscar el registro, insertarlo y actualizarlo), sobre un pedido que
    /// no existe y dentro de una transaccion que nunca se confirma.
    private async Task PrepareDatabaseAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var record = new PaymentRecord { OrderId = Guid.NewGuid(), AmountCents = 1, Status = PaymentStatuses.Aprobado };
        await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.OrderId == record.OrderId, ct);
        db.Payments.Add(record);
        await db.SaveChangesAsync(ct);
        await db.Payments.Where(p => p.OrderId == record.OrderId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, PaymentStatuses.Reembolsado)
                .SetProperty(p => p.RefundedAt, DateTimeOffset.UtcNow), ct);
        await tx.RollbackAsync(ct);
    }

    /// Las claves con las que se valida la firma del token quedan en el mismo cache que usa la autenticacion.
    private async Task PrepareSigningKeysAsync(CancellationToken ct)
    {
        var keys = jwt.Get(JwtBearerDefaults.AuthenticationScheme).ConfigurationManager;
        // WaitAsync: la libreria no corta la descarga con el token; sin esto, un Keycloak que no contesta frenaria el arranque
        // hasta que venza el timeout de HTTP (1 minuto).
        if (keys is not null) await keys.GetConfigurationAsync(ct).WaitAsync(ct);
    }
}
