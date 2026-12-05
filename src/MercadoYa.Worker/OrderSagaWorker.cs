using System.Text;
using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace MercadoYa.Worker;

/// Consumidor RabbitMQ de la SAGA del checkout (ver OrderSagaProcessor para la logica y docs/secuencia-checkout-saga.md).
///  - Cola `orders` (quorum, creada por infra/rabbitmq/definitions.json), ack manual y prefetch 10. El worker procesa UN mensaje a la
///    vez (el consumidor despacha de a uno); el prefetch deja que los mensajes que esperan para volver a la cola (ver abajo) no ocupen
///    el lugar de los demas. Se pueden levantar varias replicas del worker (docker compose up --scale worker=2): RabbitMQ reparte los
///    mensajes y el UPDATE condicional del pedido evita que dos replicas lo finalicen dos veces.
///  - Ack solo despues de dejar el pedido en su estado final. Si el worker muere a mitad de camino, RabbitMQ reentrega.
///  - Requeue (fallo transitorio) -> pausa de 10 s y basic.reject con requeue; tras x-delivery-limit (5) el mensaje pasa al DLX y queda
///    en `orders.dead`. La pausa NO bloquea al worker: corre aparte, con el mensaje todavia sin confirmar, y mientras tanto el worker
///    atiende los demas pedidos. (Esperarla dentro del handler con prefetch 1 dejaba al worker ocupado ~50 s por cada pedido que no
///    se podia compensar, por ejemplo una devolucion con Payments caido, y los pedidos que venian detras esperaban.)
///    Se usa reject y NO nack: desde RabbitMQ 4.3 un basic.nack con requeue no suma al limite de entregas (el mensaje se reintentaria
///    para siempre), mientras que basic.reject si cuenta como intento fallido.
///  - Si RabbitMQ no esta disponible al arrancar (o se cae) el worker reintenta conectarse cada 5 s; la libreria recupera sola
///    la conexion y el consumidor ante cortes cortos.
public sealed class OrderSagaWorker(IServiceScopeFactory scopes, RabbitMqOptions options, ILogger<OrderSagaWorker> logger, TimeSpan? requeueDelay = null) : BackgroundService
{
    public static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    /// Pausa antes de devolver un mensaje a la cola. Con x-delivery-limit 5 son ~50 s de margen, mas que los 30 s que el circuit breaker
    /// de stock queda abierto: asi una caida corta del stock no manda pedidos a orders.dead.
    public static readonly TimeSpan DefaultRequeueDelay = TimeSpan.FromSeconds(10);
    /// Mensajes que RabbitMQ puede dar a una replica sin confirmar: los que se procesan (uno a la vez) mas los que esperan su pausa.
    public const ushort PrefetchCount = 10;

    /// Los tests de integracion la acortan (requeueDelay); en produccion queda el valor por defecto.
    private TimeSpan RequeueDelay => requeueDelay ?? DefaultRequeueDelay;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConsumeAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "No se pudo consumir la cola {Queue} en {Host}:{Port}; se reintenta en {Seconds} s",
                    RabbitTopology.Queue, options.Host, options.Port, ReconnectDelay.TotalSeconds);
                try { await Task.Delay(ReconnectDelay, stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }
        logger.LogInformation("OrderSagaWorker detenido");
    }

    private async Task ConsumeAsync(CancellationToken ct)
    {
        var factory = new ConnectionFactory
        {
            HostName = options.Host,
            Port = options.Port,
            UserName = options.User,
            Password = options.Password,
            VirtualHost = options.VirtualHost,
            ClientProvidedName = $"mercadoya-worker-{Environment.MachineName}",   // se ve en RabbitMQ Management (una conexion por replica)
            AutomaticRecoveryEnabled = true,
            NetworkRecoveryInterval = ReconnectDelay,
        };
        await using var connection = await factory.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: PrefetchCount, global: false, cancellationToken: ct);

        // Las respuestas al broker (ack / reject) salen del handler y de las pausas pendientes: se hacen de a una por canal.
        var settle = new SemaphoreSlim(1, 1);
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) => OnMessageAsync(channel, settle, delivery, ct);
        await channel.BasicConsumeAsync(RabbitTopology.Queue, autoAck: false, consumer, ct);
        logger.LogInformation("OrderSagaWorker consumiendo la cola {Queue} (prefetch {Prefetch}, ack manual)", RabbitTopology.Queue, PrefetchCount);

        await Task.Delay(Timeout.Infinite, ct);   // la conexion y el consumidor se recuperan solos; se sale al detener el host
    }

    private async Task OnMessageAsync(IChannel channel, SemaphoreSlim settle, BasicDeliverEventArgs delivery, CancellationToken ct)
    {
        var correlationId = ReadCorrelationId(delivery.BasicProperties);
        using var correlation = CorrelationContext.Begin(CorrelationContext.FromIncoming(correlationId));   // viaja al stock (HTTP) y a Payments (gRPC)
        using var logScope = logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = correlationId, ["OrderId"] = delivery.BasicProperties.MessageId });

        MessageDisposition disposition;
        try
        {
            using var scope = scopes.CreateScope();   // DbContext e HttpClient por mensaje
            var processor = scope.ServiceProvider.GetRequiredService<OrderSagaProcessor>();
            disposition = await processor.HandleAsync(delivery.Body, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;   // apagado en curso: sin ack, RabbitMQ lo reentrega al volver a arrancar
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error inesperado procesando el mensaje; se devuelve a la cola");
            disposition = MessageDisposition.Requeue;
        }

        try
        {
            switch (disposition)
            {
                case MessageDisposition.Ack:
                    await SettleAsync(settle, c => channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, c).AsTask(), ct);
                    break;
                case MessageDisposition.DeadLetter:
                    await SettleAsync(settle, c => channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, c).AsTask(), ct);   // -> DLX orders.dlx -> orders.dead
                    break;
                default:
                    // No se espera aca: el mensaje sigue sin confirmar (ocupa un lugar del prefetch, no al worker) y vuelve a la cola cuando
                    // pasa la pausa. Mientras tanto el worker sigue con los demas pedidos.
                    _ = RequeueLaterAsync(channel, settle, delivery.DeliveryTag, ct);
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // Canal cerrado justo ahora: el mensaje sin ack vuelve a la cola y la SAGA es idempotente, no se pierde nada.
            logger.LogWarning(ex, "No se pudo confirmar ({Disposition}) el mensaje; RabbitMQ lo reentregara", disposition);
        }
    }

    /// Devuelve el mensaje a la cola despues de la pausa. Si el worker se apaga o el canal se cierra en el medio, el mensaje sin confirmar
    /// vuelve solo a la cola (RabbitMQ lo reentrega) y la SAGA es idempotente, asi que no se pierde nada.
    private async Task RequeueLaterAsync(IChannel channel, SemaphoreSlim settle, ulong deliveryTag, CancellationToken ct)
    {
        try
        {
            await Task.Delay(RequeueDelay, ct);
            await SettleAsync(settle, c => channel.BasicRejectAsync(deliveryTag, requeue: true, c).AsTask(), ct);   // cuenta como entrega fallida (x-delivery-limit)
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No se pudo devolver el mensaje a la cola; RabbitMQ lo reentregara");
        }
    }

    /// ack / reject de a uno por canal (los envian el handler y las pausas pendientes, que corren en hilos distintos).
    private static async Task SettleAsync(SemaphoreSlim settle, Func<CancellationToken, Task> send, CancellationToken ct)
    {
        await settle.WaitAsync(ct);
        try { await send(ct); }
        finally { settle.Release(); }
    }

    /// El publisher manda el id de correlacion en el header X-Correlation-Id (llega como bytes) y tambien en CorrelationId.
    private static string? ReadCorrelationId(IReadOnlyBasicProperties props)
    {
        if (props.Headers is not null && props.Headers.TryGetValue(MercadoYa.Shared.Headers.CorrelationId, out var raw))
            return raw switch { byte[] b => Encoding.UTF8.GetString(b), string s => s, _ => raw?.ToString() };
        return props.CorrelationId;
    }
}
