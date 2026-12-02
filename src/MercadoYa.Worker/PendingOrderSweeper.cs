using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;

namespace MercadoYa.Worker;

/// Barredor de pedidos Pendiente (ver PendingOrderPolicy). Cada SweepInterval reclama los pedidos Pendiente que hace mas de
/// RepublishAfter que no se publican y vuelve a publicar su OrderRequested. Resuelve dos cosas:
///  - la API cayo entre guardar el pedido y publicarlo (el pedido existe pero no hay mensaje);
///  - el mensaje se perdio o el consumidor lo descarto sin resolver el pedido.
/// No decide nada del pedido: el vencimiento (a los ExpireAfter) lo aplica la SAGA cuando llega el mensaje. Publicar de mas es
/// inocuo porque la SAGA ignora un mensaje de un pedido ya resuelto. Con varias replicas del worker el reclamo es atomico
/// (FOR UPDATE SKIP LOCKED), asi que cada pedido lo republica una sola.
public sealed class PendingOrderSweeper(IServiceScopeFactory scopes, IOrderPublisher publisher, PendingOrderPolicy policy,
    ILogger<PendingOrderSweeper> logger) : BackgroundService
{
    /// Tope de pedidos por pasada: si hay mas (por ejemplo tras una caida larga) siguen en la proxima.
    public const int BatchSize = 100;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(policy.SweepInterval);
        logger.LogInformation("PendingOrderSweeper activo: republica pedidos Pendiente con mas de {Republish} y los vence a los {Expire}",
            policy.RepublishAfter, policy.ExpireAfter);
        try
        {
            do
            {
                try { await SweepOnceAsync(stoppingToken); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Fallo la pasada del barredor de pedidos Pendiente; se reintenta en {Interval}", policy.SweepInterval);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        logger.LogInformation("PendingOrderSweeper detenido");
    }

    /// Una pasada. Devuelve cuantos mensajes publico. Si un pedido no se puede publicar (RabbitMQ caido) sigue con el resto: ya
    /// quedo marcado como publicado, asi que se reintenta cuando pasen otros RepublishAfter.
    public async Task<int> SweepOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var pending = scope.ServiceProvider.GetRequiredService<IPendingOrderStore>();
        var orders = scope.ServiceProvider.GetRequiredService<ISagaOrderStore>();

        var ids = await pending.ClaimStaleAsync(policy.RepublishAfter, BatchSize, ct);
        var published = 0;
        foreach (var id in ids)
        {
            var order = await orders.FindForSagaAsync(id, ct);
            if (order is null || order.Status != OrderStatus.Pendiente) continue;   // lo resolvieron entre el reclamo y ahora
            try
            {
                await publisher.PublishAsync(order.ToRequestedMessage(), Guid.NewGuid().ToString("N"), ct);
                published++;
                logger.LogWarning("Pedido {OrderId} Pendiente desde {Created:u}: se volvio a publicar", id, order.CreatedAt);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "No se pudo volver a publicar el pedido {OrderId}; se reintenta mas tarde", id);
            }
        }
        return published;
    }
}
