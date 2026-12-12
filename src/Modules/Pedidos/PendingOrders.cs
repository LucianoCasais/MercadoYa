using Microsoft.Extensions.Configuration;

namespace MercadoYa.Modules.Pedidos;

/// Que pasa con un pedido que se queda Pendiente (la API lo guardo pero nadie lo proceso todavia).
/// - A los RepublishAfter (2 min) sin novedades, el barredor del worker vuelve a publicar OrderRequested, cada RepublishAfter.
///   Cubre el caso en que la API cae entre guardar el pedido y publicarlo, y tambien un mensaje perdido. Es seguro porque la
///   SAGA es idempotente: un mensaje de mas se ignora.
/// - A los ExpireAfter (15 min) el pedido pasa a Rechazado (Vencido): la SAGA devuelve el cobro si hubo y libera el stock.
/// Config (todas en segundos): Orders:RepublishAfterSeconds, Orders:SweepIntervalSeconds y Orders:ExpireAfterSeconds.
public sealed record PendingOrderPolicy(TimeSpan RepublishAfter, TimeSpan SweepInterval, TimeSpan ExpireAfter)
{
    public static readonly PendingOrderPolicy Default = new(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(15));

    public static PendingOrderPolicy From(IConfiguration config)
    {
        var s = config.GetSection("Orders");
        return new(Seconds(s["RepublishAfterSeconds"], Default.RepublishAfter), Seconds(s["SweepIntervalSeconds"], Default.SweepInterval),
            Seconds(s["ExpireAfterSeconds"], Default.ExpireAfter));
    }

    private static TimeSpan Seconds(string? text, TimeSpan fallback) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) && v > 0
            ? TimeSpan.FromSeconds(v) : fallback;
}

/// Puerto del barredor: reclama pedidos Pendiente para volver a publicarlos.
public interface IPendingOrderStore
{
    /// Devuelve (y marca como publicados ahora) hasta `limit` pedidos Pendiente cuya ultima publicacion fue hace mas de `olderThan`.
    /// El reclamo es atomico (FOR UPDATE SKIP LOCKED): con dos workers barriendo a la vez, cada pedido lo reclama uno solo.
    Task<IReadOnlyList<Guid>> ClaimStaleAsync(TimeSpan olderThan, int limit, CancellationToken ct);
}

/// Puerto del worker para terminar las cancelaciones que quedaron con el stock sin liberar (Order.StockReleasePending): la devolucion
/// del cobro ya se hizo y no se puede deshacer, asi que el pedido quedo Cancelado y lo que falta es solo devolver el stock.
public interface IPendingStockReleaseStore
{
    /// Hasta `limit` pedidos Cancelado con el stock pendiente de liberar, los que hace mas que esperan primero.
    Task<IReadOnlyList<Guid>> ListPendingStockReleasesAsync(int limit, CancellationToken ct);
    /// Baja la marca de un pedido cuyo stock ya se libero. Devuelve false si ya no la tenia (otro worker se adelanto).
    Task<bool> MarkStockReleasedAsync(Guid orderId, CancellationToken ct);
}
