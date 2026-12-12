using MercadoYa.Shared;
using Microsoft.Extensions.Logging;

namespace MercadoYa.Modules.Pedidos;

// ---- DTOs de la API (POST /api/v1/orders) ----
public sealed record OrderLineRequest(int ProductId, int Quantity);
/// DeliveryMethod es "Retiro" (en el local) o "Envio" (a domicilio). DeliveryAddress solo se usa con Envio. Telefono y email de contacto
/// son siempre obligatorios.
/// ExpectedTotalCents (opcional) es el total que el cliente vio al confirmar: si los precios cambiaron desde entonces, la API no crea el
/// pedido y responde 409 con el total actual, para que el cliente confirme de nuevo con los precios nuevos. Si no se manda, se cobra el actual.
public sealed record CreateOrderRequest(IReadOnlyList<OrderLineRequest>? Items, string? DeliveryMethod = null, string? DeliveryAddress = null,
    string? ContactPhone = null, string? ContactEmail = null, long? ExpectedTotalCents = null);
public sealed record OrderLineResponse(int ProductId, string ProductName, long UnitPriceCents, int Quantity);
public sealed record OrderResponse(Guid Id, string Status, string? Reason, long TotalCents, DateTimeOffset CreatedAt, IReadOnlyList<OrderLineResponse> Items, string BuyerName,
    string DeliveryMethod, string? DeliveryAddress, string ContactPhone, string ContactEmail);

// ---- Puertos: el modulo Pedidos no conoce a Catalogo, Inventario ni Payments, solo estas interfaces. ----
public sealed record ProductInfo(int Id, string Name, long PriceCents, bool Active);
/// Motivo con el que queda registrado el movimiento de stock al devolver lo reservado.
public enum StockReleaseReason { Liberacion, Cancelacion }

public enum StockReserveOutcome { Reserved, InsufficientStock, Unavailable }
/// Confirmed = la reserva quedo Confirmada (ahora o antes); NotReserved = el pedido no tiene reserva; Released = su stock ya se
/// devolvio y no se puede confirmar.
public enum StockConfirmOutcome { Confirmed, NotReserved, Released }
public enum PaymentOutcome { Approved, Rejected, Unavailable }
public sealed record PaymentResult(PaymentOutcome Outcome, string? Reason = null);

public interface IProductLookup
{
    /// Devuelve los productos que existen (activos o no) entre los ids pedidos.
    Task<IReadOnlyDictionary<int, ProductInfo>> GetAsync(IReadOnlyCollection<int> ids, CancellationToken ct);
}

public interface IStockClient
{
    Task<StockReserveOutcome> ReserveAsync(Guid orderId, IReadOnlyList<OrderLineRequest> items, CancellationToken ct);
    /// Idempotente: liberar un pedido sin reserva (o ya liberado) no hace nada.
    Task ReleaseAsync(Guid orderId, CancellationToken ct);

    /// Libera el stock indicando por que (queda en el historial de movimientos). Por defecto es la liberacion de siempre; los clientes
    /// que saben enviar el motivo (HttpStockClient y el decorador de resiliencia) lo reemplazan.
    Task ReleaseAsync(Guid orderId, StockReleaseReason reason, CancellationToken ct) => ReleaseAsync(orderId, ct);

    /// Confirma la reserva de un pedido cuyo cobro se aprobo (Reservada -> Confirmada): desde ahi, la compensacion de la SAGA
    /// ya no puede devolver ese stock; solo la cancelacion del admin. Idempotente. Por defecto responde Confirmed sin llamar a
    /// nadie (los dobles de prueba que no lo necesitan); HttpStockClient y el decorador de resiliencia lo implementan.
    Task<StockConfirmOutcome> ConfirmAsync(Guid orderId, CancellationToken ct) => Task.FromResult(StockConfirmOutcome.Confirmed);
}

public interface IPaymentGateway
{
    Task<PaymentResult> ChargeAsync(Guid orderId, long amountCents, CancellationToken ct);
}

public interface IOrderRepository
{
    Task<Order?> FindByKeyAsync(string userId, string idempotencyKey, CancellationToken ct);
    /// Pedido del usuario indicado; null si no existe o es de otro usuario.
    Task<Order?> FindByIdAsync(string userId, Guid orderId, CancellationToken ct);
    /// false si ya existe un pedido con el mismo (UserId, IdempotencyKey).
    Task<bool> TryAddAsync(Order order, CancellationToken ct);
    Task SaveAsync(CancellationToken ct);
}

/// Accepted = el pedido quedo Pendiente y se publico a RabbitMQ (modo Async, responde 202). BrokerDown = no se pudo publicar (503).
/// KeyReused = la clave de idempotencia ya se uso para un pedido con otro contenido (409): no se devuelve ese pedido ni se crea otro.
/// PriceChanged = el total que vio el cliente ya no coincide con los precios actuales (409): no se creo ningun pedido; CurrentTotalCents es el total de hoy.
public sealed record PlaceOrderResult(OrderResponse? Order, string? Error, bool Replayed, bool Accepted = false, bool BrokerDown = false, bool KeyReused = false,
    bool PriceChanged = false, long? CurrentTotalCents = null)
{
    public bool IsValid => Error is null;
    public static PlaceOrderResult Fail(string error) => new(null, error, false);
    public static PlaceOrderResult Reused() => new(null,
        "Esa clave de idempotencia ya se usó para un pedido con otro contenido. Para hacer un pedido nuevo hay que usar una clave nueva.", false, KeyReused: true);
    public static PlaceOrderResult PriceChange(long currentTotalCents) => new(null,
        "Los precios cambiaron desde que armaste el pedido. Revisá el total actual y confirmá de nuevo.", false, PriceChanged: true, CurrentTotalCents: currentTotalCents);
}

/// Checkout. Dos modos (Checkout:Mode, ver CheckoutOptions):
///  - Sync (valor por defecto del codigo y de appsettings.json; el compose usa Async): crea el pedido, reserva stock, cobra y lo deja en su estado final dentro de la request.
///  - Async (el del docker-compose): crea el pedido Pendiente, publica OrderRequested en RabbitMQ (con confirms) y devuelve 202; la SAGA
///    (reservar, cobrar, confirmar o compensar) la ejecuta el worker. Si no se puede publicar, el pedido queda Rechazado
///    (BrokerNoDisponible) y la API responde 503: no quedan pedidos huerfanos.
/// Las compensaciones (liberar stock) siguen la logica de la SAGA documentada.
public sealed class CheckoutService(IProductLookup products, IStockClient stock, IPaymentGateway payments,
    IOrderRepository orders, ILogger<CheckoutService> logger, IOrderPublisher? publisher = null, CheckoutOptions? options = null,
    IPaymentRefunds? refunds = null)
{
    public const int MaxLines = 50;
    public const int MaxQuantityPerLine = 99;
    public const int MaxIdempotencyKeyLength = 100;

    /// buyerName sale del token (nunca del cuerpo de la request) y se guarda en el pedido.
    public async Task<PlaceOrderResult> PlaceAsync(string userId, string? idempotencyKey, CreateOrderRequest? request, CancellationToken ct,
        string? buyerName = null, string? correlationId = null)
    {
        if (string.IsNullOrWhiteSpace(userId)) return PlaceOrderResult.Fail("Usuario no identificado.");
        var key = idempotencyKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > MaxIdempotencyKeyLength)
            return PlaceOrderResult.Fail("Falta el header Idempotency-Key (hasta 100 caracteres).");

        var lines = Normalize(request?.Items, out var error);
        if (lines is null) return PlaceOrderResult.Fail(error!);
        var delivery = DeliveryInfo.Parse(request?.DeliveryMethod, request?.DeliveryAddress, request?.ContactPhone, request?.ContactEmail, out var deliveryError);
        if (delivery is null) return PlaceOrderResult.Fail(deliveryError!);

        // Reintento de una request ya procesada (doble clic, reintento de red): se devuelve el mismo pedido.
        var existing = await orders.FindByKeyAsync(userId, key, ct);
        if (existing is not null) return Replay(existing, lines, delivery);

        var found = await products.GetAsync(lines.Select(l => l.ProductId).ToArray(), ct);
        foreach (var l in lines)
            if (!found.TryGetValue(l.ProductId, out var p) || !p.Active)
            {
                // Con el nombre si se conoce (producto dado de baja); si ya no existe, solo se puede decir cual es por su numero.
                var which = p is null ? $"El producto {l.ProductId}" : $"\"{p.Name}\"";
                return PlaceOrderResult.Fail($"{which} ya no está disponible. Quitalo del carrito y volvé a confirmar.");
            }

        var order = new Order { UserId = userId, IdempotencyKey = key, BuyerName = BuyerInfo.Clean(buyerName) };
        order.SetDelivery(delivery);
        foreach (var l in lines)
        {
            var p = found[l.ProductId];
            order.Items.Add(new OrderItem { OrderId = order.Id, ProductId = p.Id, ProductName = p.Name, UnitPriceCents = p.PriceCents, Quantity = l.Quantity });
        }
        order.TotalCents = order.Items.Sum(i => i.UnitPriceCents * i.Quantity);   // precios congelados al comprar
        // Los precios pudieron cambiar entre que el cliente armo el pedido y lo confirmo: se avisa antes de crear nada ni cobrar.
        // Va despues de buscar la clave: un reintento de un pedido ya creado devuelve ese pedido, aunque el precio haya cambiado despues.
        if (request?.ExpectedTotalCents is { } expected && expected != order.TotalCents) return PlaceOrderResult.PriceChange(order.TotalCents);
        order.RecordCreation(OrderActor.Cliente(order.BuyerName, userId));   // primera fila del historial de estados

        if (!await orders.TryAddAsync(order, ct))
        {
            // Dos requests simultaneas con la misma clave: gano la otra.
            existing = await orders.FindByKeyAsync(userId, key, ct);
            return existing is null ? PlaceOrderResult.Fail("No se pudo registrar el pedido.") : Replay(existing, lines, delivery);
        }

        if (options?.Mode == CheckoutMode.Async) return await PublishAsync(order, correlationId, ct);

        // Desde aca el pedido existe y hay que llevarlo a un estado final aunque el cliente se desconecte: si se cancelara a mitad de
        // camino quedaria cobrado sin confirmar (o con stock reservado). Los pasos siguientes ya no usan el token de la request.
        ct = CancellationToken.None;

        // Paso 2 de la SAGA: reservar stock.
        var reserve = await ReserveAsync(order, lines, ct);
        if (reserve != StockReserveOutcome.Reserved)
        {
            if (reserve == StockReserveOutcome.Unavailable) await ReleaseSafelyAsync(order.Id, ct);   // por si la reserva se aplico
            order.TryTransition(OrderStatus.Rechazado,
                reserve == StockReserveOutcome.InsufficientStock ? RejectionReason.SinStock : RejectionReason.StockNoDisponible, OrderActor.Checkout);
            await orders.SaveAsync(ct);
            return new PlaceOrderResult(ToResponse(order), null, false);
        }

        // Paso 3 de la SAGA: cobrar. Si falla, compensar liberando el stock.
        var payment = await ChargeAsync(order, ct);
        switch (payment.Outcome)
        {
            case PaymentOutcome.Approved:
                order.TryTransition(OrderStatus.Confirmado, actor: OrderActor.Checkout);
                break;
            case PaymentOutcome.Rejected:
                await ReleaseSafelyAsync(order.Id, ct);
                order.TryTransition(OrderStatus.Rechazado, RejectionReason.PagoFallido, OrderActor.Checkout);
                break;
            default:
                // Sin respuesta de Pagos el cobro pudo haberse aplicado igual: se libera el stock y se pide la devolucion (idempotente,
                // no devuelve si no hubo cobro), como la SAGA del worker. Si Pagos sigue caido el cobro queda para revisar a mano.
                await ReleaseSafelyAsync(order.Id, ct);
                await RefundSafelyAsync(order, ct);
                order.TryTransition(OrderStatus.Rechazado, RejectionReason.PagoNoDisponible, OrderActor.Checkout);
                break;
        }
        await orders.SaveAsync(ct);
        if (order.Status == OrderStatus.Confirmado) await ConfirmSafelyAsync(order.Id, ct);   // despues de guardar el pedido, como la SAGA
        return new PlaceOrderResult(ToResponse(order), null, false);
    }

    /// Reintento con una clave ya usada: si el carrito es el mismo se devuelve el pedido existente; si es otro, la clave se reutilizo
    /// por error y devolver aquel pedido haria creer que se compro lo nuevo. Se compara producto y cantidad (precios y nombres no) y
    /// los datos de entrega y contacto: la misma compra con otra direccion tambien es otro pedido.
    private static PlaceOrderResult Replay(Order existing, IReadOnlyList<OrderLineRequest> lines, DeliveryInfo delivery)
    {
        var same = existing.Items.Count == lines.Count && delivery.Matches(existing)
            && existing.Items.OrderBy(i => i.ProductId).Zip(lines, (i, l) => i.ProductId == l.ProductId && i.Quantity == l.Quantity).All(x => x);
        return same ? new PlaceOrderResult(ToResponse(existing), null, true) : PlaceOrderResult.Reused();
    }

    /// Modo Async: el pedido ya esta guardado como Pendiente; se publica OrderRequested y se responde sin esperar a la SAGA.
    private async Task<PlaceOrderResult> PublishAsync(Order order, string? correlationId, CancellationToken ct)
    {
        if (publisher is null) throw new InvalidOperationException("Checkout:Mode=Async requiere un IOrderPublisher registrado (AddOrderMessaging).");
        try
        {
            await publisher.PublishAsync(order.ToRequestedMessage(), correlationId ?? Guid.NewGuid().ToString("N"), ct);
            return new PlaceOrderResult(ToResponse(order), null, false, Accepted: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Sin mensaje no hay quien procese el pedido: se rechaza ya (nada que compensar, todavia no se reservo stock).
            logger.LogError(ex, "No se pudo publicar el pedido {OrderId}; se rechaza por BrokerNoDisponible", order.Id);
            order.TryTransition(OrderStatus.Rechazado, RejectionReason.BrokerNoDisponible, OrderActor.Checkout);
            await orders.SaveAsync(ct);
            return new PlaceOrderResult(ToResponse(order), "No pudimos enviar el pedido a procesar.", false, BrokerDown: true);
        }
    }

    /// Consulta de un pedido propio (seguimiento). Devuelve null si no existe o pertenece a otro usuario.
    public async Task<OrderResponse?> GetAsync(string userId, Guid orderId, CancellationToken ct)
    {
        var order = await orders.FindByIdAsync(userId, orderId, ct);
        return order is null ? null : ToResponse(order);
    }

    /// Valida y unifica las lineas: al menos una, ninguna nula, cantidades de 1 a 99, ids positivos, sin ids repetidos (se suman).
    /// Las cantidades se suman como long: dos lineas del mismo producto con int.MaxValue desbordarian un int (y darian 500).
    public static IReadOnlyList<OrderLineRequest>? Normalize(IReadOnlyList<OrderLineRequest>? items, out string? error)
    {
        error = null;
        if (items is null || items.Count == 0) { error = "El pedido debe tener al menos un item."; return null; }
        if (items.Any(i => i is null)) { error = "Hay una linea vacia en el pedido."; return null; }   // el JSON [null] llega como elemento nulo
        if (items.Any(i => i.ProductId <= 0)) { error = "Hay un producto con id invalido."; return null; }
        if (items.Any(i => i.Quantity <= 0)) { error = "Las cantidades deben ser mayores a 0."; return null; }

        var merged = items.GroupBy(i => i.ProductId)
            .Select(g => (ProductId: g.Key, Quantity: g.Sum(x => (long)x.Quantity)))
            .OrderBy(l => l.ProductId)
            .ToList();
        if (merged.Count > MaxLines) { error = $"El pedido no puede tener mas de {MaxLines} productos distintos."; return null; }
        if (merged.Any(l => l.Quantity > MaxQuantityPerLine)) { error = $"La cantidad maxima por producto es {MaxQuantityPerLine}."; return null; }
        return merged.Select(l => new OrderLineRequest(l.ProductId, (int)l.Quantity)).ToList();
    }

    public static OrderResponse ToResponse(Order o) => new(
        o.Id, o.Status.ToString(), o.Reason?.ToString(), o.TotalCents, o.CreatedAt,
        o.Items.OrderBy(i => i.ProductId).Select(i => new OrderLineResponse(i.ProductId, i.ProductName, i.UnitPriceCents, i.Quantity)).ToList(),
        o.BuyerName, o.DeliveryMethod.ToString(), o.DeliveryAddress, o.ContactPhone, o.ContactEmail);

    private async Task<StockReserveOutcome> ReserveAsync(Order order, IReadOnlyList<OrderLineRequest> lines, CancellationToken ct)
    {
        try { return await stock.ReserveAsync(order.Id, lines, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Fallo la reserva de stock del pedido {OrderId}", order.Id);
            return StockReserveOutcome.Unavailable;
        }
    }

    private async Task<PaymentResult> ChargeAsync(Order order, CancellationToken ct)
    {
        try { return await payments.ChargeAsync(order.Id, order.TotalCents, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Fallo el cobro del pedido {OrderId}", order.Id);
            return new PaymentResult(PaymentOutcome.Unavailable, "Servicio de pagos no disponible");
        }
    }

    /// Marca la reserva como Confirmada. Si falla no se deshace nada: el pedido ya esta Confirmado y el stock descontado; en modo Sync
    /// no hay reintento, y la reserva Reservada igual se devuelve si el admin cancela el pedido.
    private async Task ConfirmSafelyAsync(Guid orderId, CancellationToken ct)
    {
        try
        {
            var outcome = await stock.ConfirmAsync(orderId, ct);
            if (outcome != StockConfirmOutcome.Confirmed)
                logger.LogError("El pedido {OrderId} esta Confirmado pero su reserva de stock no se pudo confirmar: {Outcome}", orderId, outcome);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "No se pudo confirmar la reserva de stock del pedido {OrderId}", orderId);
        }
    }

    /// Pide la devolucion del cobro de un pedido que se rechaza sin saber si Pagos llego a cobrarlo (idempotente: si no hubo cobro, no
    /// devuelve nada). Si no se puede, queda registrado: el cobro se revisa a mano. Sin IPaymentRefunds registrado (pruebas) no hace nada.
    private async Task RefundSafelyAsync(Order order, CancellationToken ct)
    {
        if (refunds is null) return;
        try
        {
            if (await refunds.RefundAsync(order.Id, order.TotalCents, ct) == RefundOutcome.Unavailable)
                logger.LogError("No se pudo confirmar ni devolver el cobro del pedido {OrderId} (Pagos no responde): revisar a mano", order.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Fallo la devolucion del cobro del pedido {OrderId}: revisar a mano", order.Id);
        }
    }

    private async Task ReleaseSafelyAsync(Guid orderId, CancellationToken ct)
    {
        try { await stock.ReleaseAsync(orderId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Compensacion fallida: en la SAGA asincrona esto deja el mensaje sin ack para reintentarlo.
            logger.LogError(ex, "No se pudo liberar el stock del pedido {OrderId}", orderId);
        }
    }
}
