using MercadoYa.Shared;

namespace MercadoYa.Modules.Pedidos;

public sealed class Order
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    /// Nombre de quien compra, copiado del token al crear el pedido (queda congelado, como los precios).
    public string BuyerName { get; set; } = "";
    public OrderStatus Status { get; private set; } = OrderStatus.Pendiente;
    public RejectionReason? Reason { get; private set; }
    public long TotalCents { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// Ultima vez que se publico OrderRequested para este pedido (el alta o una republicacion del barredor del worker).
    public DateTimeOffset PublishedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<OrderItem> Items { get; set; } = [];
    /// Historial de estados (una fila por cada cambio, el alta incluida). No se carga con el pedido: solo se agregan filas nuevas.
    public List<OrderStatusChange> History { get; set; } = [];

    /// Registra el alta del pedido (sin estado anterior) en el historial. Se llama una sola vez, al crearlo.
    public void RecordCreation(OrderActor actor) => AddHistory(null, Status, null, actor, CreatedAt);

    /// Maquina de estados: Pendiente -> Confirmado | Rechazado; Confirmado -> Entregado | Cancelado.
    /// Cada cambio valido queda en el historial con quien lo hizo (actor); si no se indica, figura "Sistema".
    public bool TryTransition(OrderStatus to, RejectionReason? reason = null, OrderActor? actor = null)
    {
        var allowed = (Status, to) is (OrderStatus.Pendiente, OrderStatus.Confirmado) or (OrderStatus.Pendiente, OrderStatus.Rechazado)
            or (OrderStatus.Confirmado, OrderStatus.Entregado) or (OrderStatus.Confirmado, OrderStatus.Cancelado);
        if (!allowed || (to == OrderStatus.Rechazado) != reason.HasValue) return false;
        var from = Status;
        Status = to; Reason = reason; UpdatedAt = DateTimeOffset.UtcNow;
        AddHistory(from, to, reason, actor ?? OrderActor.Sistema, UpdatedAt);
        return true;
    }

    private void AddHistory(OrderStatus? from, OrderStatus to, RejectionReason? reason, OrderActor actor, DateTimeOffset at) =>
        History.Add(new OrderStatusChange
        {
            OrderId = Id, FromStatus = from, ToStatus = to, Reason = reason, ActorType = actor.Type, ActorName = actor.Name, CreatedAt = at,
        });
}

/// Quien hizo un cambio de estado.
public enum OrderActorType { Cliente, Admin, Sistema }

/// Quien hizo un cambio de estado: una persona (cliente o admin, con el nombre que viene en su token) o un componente del sistema.
public sealed record OrderActor(OrderActorType Type, string Name)
{
    public const int MaxNameLength = 150;
    public static readonly OrderActor Sistema = new(OrderActorType.Sistema, "Sistema");
    /// SAGA del worker: confirma o rechaza los pedidos Pendiente (tambien al vencerlos).
    public static readonly OrderActor Saga = new(OrderActorType.Sistema, "SAGA (worker)");
    /// Checkout sincrono de la API (Checkout:Mode=Sync) y rechazo por broker caido.
    public static readonly OrderActor Checkout = new(OrderActorType.Sistema, "Checkout (API)");

    public static OrderActor Cliente(string? name) => new(OrderActorType.Cliente, Named(name, "Cliente"));
    public static OrderActor Admin(string? name) => new(OrderActorType.Admin, Named(name, "Admin"));

    private static string Named(string? name, string fallback)
    {
        var t = name?.Trim();
        if (string.IsNullOrEmpty(t)) return fallback;
        return t.Length > MaxNameLength ? t[..MaxNameLength] : t;
    }
}

/// Una fila del historial de estados de un pedido (tabla pedidos."OrderStatusHistory"). FromStatus null = el alta del pedido.
public sealed class OrderStatusChange
{
    public long Id { get; set; }
    public Guid OrderId { get; set; }
    public OrderStatus? FromStatus { get; set; }
    public OrderStatus ToStatus { get; set; }
    public RejectionReason? Reason { get; set; }
    public OrderActorType ActorType { get; set; }
    public string ActorName { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class OrderItem
{
    public Guid OrderId { get; set; } public int ProductId { get; set; }
    public string ProductName { get; set; } = ""; public long UnitPriceCents { get; set; } public int Quantity { get; set; }
}
