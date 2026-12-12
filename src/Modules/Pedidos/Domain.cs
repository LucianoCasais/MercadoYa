using MercadoYa.Shared;

namespace MercadoYa.Modules.Pedidos;

public sealed class Order
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    /// Nombre de quien compra, copiado del token al crear el pedido (queda congelado, como los precios).
    public string BuyerName { get; set; } = "";
    /// Forma de entrega y datos de contacto indicados al comprar (quedan congelados con el pedido, como los precios). La direccion solo
    /// existe con Envio. Los valores por defecto son solo los de un Order recien construido: CheckoutService siempre los completa.
    public DeliveryMethod DeliveryMethod { get; set; } = DeliveryMethod.Retiro;
    public string? DeliveryAddress { get; set; }
    public string ContactPhone { get; set; } = "";
    public string ContactEmail { get; set; } = "";
    public OrderStatus Status { get; private set; } = OrderStatus.Pendiente;
    public RejectionReason? Reason { get; private set; }
    public long TotalCents { get; set; }
    public string IdempotencyKey { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// Ultima vez que se publico OrderRequested para este pedido (el alta o una republicacion del barredor del worker).
    public DateTimeOffset PublishedAt { get; set; } = DateTimeOffset.UtcNow;
    /// El pedido se cancelo y el cobro ya se devolvio, pero Inventario no respondio al liberar el stock: el stock sigue retenido y el
    /// worker lo libera apenas Inventario vuelva (PendingStockReleaseSweeper), y entonces baja la marca. Solo puede estar en true en un
    /// pedido Cancelado (CHECK ck_order_stockpending).
    public bool StockReleasePending { get; set; }
    public List<OrderItem> Items { get; set; } = [];
    /// Historial de estados (una fila por cada cambio, el alta incluida). No se carga con el pedido: solo se agregan filas nuevas.
    public List<OrderStatusChange> History { get; set; } = [];

    public void SetDelivery(DeliveryInfo d)
    {
        DeliveryMethod = d.Method;
        DeliveryAddress = d.Method == DeliveryMethod.Envio ? d.Address : null;
        ContactPhone = d.Phone;
        ContactEmail = d.Email;
    }

    /// Registra el alta del pedido (sin estado anterior) en el historial. Se llama una sola vez, al crearlo.
    public void RecordCreation(OrderActor actor) => AddHistory(null, Status, null, actor, CreatedAt);

    /// Maquina de estados: Pendiente -> Confirmado | Rechazado; Confirmado -> Entregado | Cancelado.
    /// Cada cambio valido queda en el historial con quien lo hizo (actor; si no se indica, figura "Sistema") y, si hay, la nota
    /// (el motivo escrito por el admin al cancelar).
    public bool TryTransition(OrderStatus to, RejectionReason? reason = null, OrderActor? actor = null, string? note = null)
    {
        var allowed = (Status, to) is (OrderStatus.Pendiente, OrderStatus.Confirmado) or (OrderStatus.Pendiente, OrderStatus.Rechazado)
            or (OrderStatus.Confirmado, OrderStatus.Entregado) or (OrderStatus.Confirmado, OrderStatus.Cancelado);
        if (!allowed || (to == OrderStatus.Rechazado) != reason.HasValue) return false;
        var from = Status;
        Status = to; Reason = reason; UpdatedAt = DateTimeOffset.UtcNow;
        AddHistory(from, to, reason, actor ?? OrderActor.Sistema, UpdatedAt, OrderActor.CleanNote(note));
        return true;
    }

    private void AddHistory(OrderStatus? from, OrderStatus to, RejectionReason? reason, OrderActor actor, DateTimeOffset at, string? note = null) =>
        History.Add(new OrderStatusChange
        {
            OrderId = Id, FromStatus = from, ToStatus = to, Reason = reason, ActorType = actor.Type, ActorName = actor.Name,
            ActorId = actor.Id, Note = note, CreatedAt = at,
        });
}

/// Quien hizo un cambio de estado.
public enum OrderActorType { Cliente, Admin, Sistema }

/// Quien hizo un cambio de estado: una persona (cliente o admin) o un componente del sistema.
/// De una persona se guardan el nombre (para mostrarlo) y el id del token (el `sub` de Keycloak: no cambia aunque cambie el nombre);
/// un componente del sistema no tiene id.
public sealed record OrderActor(OrderActorType Type, string Name, string? Id = null)
{
    public const int MaxNameLength = 150;
    public const int MaxIdLength = 100;
    public const int MaxNoteLength = 200;
    public const int MinNoteLength = 3;
    public static readonly OrderActor Sistema = new(OrderActorType.Sistema, "Sistema");
    /// SAGA del worker: confirma o rechaza los pedidos Pendiente (tambien al vencerlos).
    public static readonly OrderActor Saga = new(OrderActorType.Sistema, "SAGA (worker)");
    /// Checkout sincrono de la API (Checkout:Mode=Sync) y rechazo por broker caido.
    public static readonly OrderActor Checkout = new(OrderActorType.Sistema, "Checkout (API)");

    public static OrderActor Cliente(string? name, string? id = null) => new(OrderActorType.Cliente, Named(name, "Cliente"), PersonId(id));
    public static OrderActor Admin(string? name, string? id = null) => new(OrderActorType.Admin, Named(name, "Admin"), PersonId(id));

    /// Nota sin espacios sobrantes ni caracteres que la base no guarda, recortada al maximo de la columna (en caracteres, como la base);
    /// null si queda vacia. La API valida la nota antes (AdminOrderService); esto es la ultima defensa.
    public static string? CleanNote(string? note)
    {
        var t = PgText.Truncate(PgText.Sanitize(note).Trim(), MaxNoteLength);
        return t.Length == 0 ? null : t;
    }

    private static string Named(string? name, string fallback)
    {
        var t = PgText.Truncate(PgText.Sanitize(name).Trim(), MaxNameLength);
        return t.Length == 0 ? fallback : t;
    }

    /// Una persona siempre lleva id (la tabla lo exige): si el token no lo trajo figura "desconocido", como en TokenUser.
    private static string PersonId(string? id)
    {
        var t = PgText.Truncate(PgText.Sanitize(id).Trim(), MaxIdLength);
        return t.Length == 0 ? "desconocido" : t;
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
    /// `sub` de Keycloak de quien lo hizo (cliente o admin); null cuando lo hizo el sistema.
    public string? ActorId { get; set; }
    /// Texto libre del admin: el motivo de la cancelacion (obligatorio al cancelar).
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class OrderItem
{
    public Guid OrderId { get; set; } public int ProductId { get; set; }
    public string ProductName { get; set; } = ""; public long UnitPriceCents { get; set; } public int Quantity { get; set; }
}
