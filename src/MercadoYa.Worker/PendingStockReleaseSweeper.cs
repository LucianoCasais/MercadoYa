using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;

namespace MercadoYa.Worker;

/// Termina las cancelaciones que quedaron con el stock sin liberar. Cuando el admin cancela un pedido, la API devuelve el cobro y
/// despues libera el stock; si Inventario no responde en ese momento, la devolucion ya no se puede deshacer, asi que el pedido queda
/// Cancelado con la marca StockReleasePending (ver AdminOrderService). Cada SweepInterval este barredor pide a Inventario que libere
/// el stock de esos pedidos (motivo Cancelacion) y, si responde, baja la marca. Es seguro repetirlo: liberar es idempotente, y con
/// varias replicas del worker lo peor que pasa es que dos pidan lo mismo (el stock vuelve una sola vez).
public sealed class PendingStockReleaseSweeper(IServiceScopeFactory scopes, PendingOrderPolicy policy,
    ILogger<PendingStockReleaseSweeper> logger) : BackgroundService
{
    /// Tope de pedidos por pasada: si hay mas siguen en la proxima.
    public const int BatchSize = 100;
    /// Si fallan tantos seguidos se corta la pasada: Inventario sigue caido y insistir con el resto solo suma esperas y ruido.
    public const int MaxConsecutiveFailures = 3;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(policy.SweepInterval);
        logger.LogInformation("PendingStockReleaseSweeper activo: libera el stock de los pedidos cancelados que quedaron pendientes, cada {Interval}",
            policy.SweepInterval);
        try
        {
            do
            {
                try { await SweepOnceAsync(stoppingToken); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Fallo la pasada del barredor de stock pendiente; se reintenta en {Interval}", policy.SweepInterval);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        logger.LogInformation("PendingStockReleaseSweeper detenido");
    }

    /// Una pasada. Devuelve cuantos pedidos quedaron con el stock liberado y la marca bajada.
    public async Task<int> SweepOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IPendingStockReleaseStore>();
        var stock = scope.ServiceProvider.GetRequiredService<IStockClient>();

        var released = 0;
        var failures = 0;
        foreach (var id in await store.ListPendingStockReleasesAsync(BatchSize, ct))
        {
            try
            {
                await stock.ReleaseAsync(id, StockReleaseReason.Cancelacion, ct);
                await store.MarkStockReleasedAsync(id, ct);
                released++;
                failures = 0;
                logger.LogWarning("Pedido {OrderId} cancelado: se libero el stock que habia quedado pendiente", id);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "No se pudo liberar el stock del pedido cancelado {OrderId}; se reintenta en la proxima pasada", id);
                if (++failures >= MaxConsecutiveFailures) break;
            }
        }
        return released;
    }
}
