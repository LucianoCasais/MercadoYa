using System.Security.Claims;
using MercadoYa.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MercadoYa.Modules.Inventario;

public sealed class StockMovement
{
    public long Id { get; set; } public int ProductId { get; set; } public int Delta { get; set; }
    public string Reason { get; set; } = ""; public Guid? OrderId { get; set; } public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// Quien hizo el movimiento (ver StockActor): Admin con su usuario de Keycloak, o Sistema.
    public string ActorType { get; set; } = ""; public string? ActorId { get; set; } public string ActorName { get; set; } = "";

    /// Movimiento nuevo firmado por `actor`.
    public static StockMovement By(StockActor actor, int productId, int delta, string reason, Guid? orderId = null) => new()
    {
        ProductId = productId, Delta = delta, Reason = reason, OrderId = orderId,
        ActorType = actor.Type, ActorId = actor.Id, ActorName = actor.Name,
    };
}

/// Valores de StockMovement.ActorType (los mismos que el CHECK de infra/postgres/init/02-mercadoya-schema.sql).
public static class StockActorTypes
{
    public const string Admin = "Admin";
    public const string Sistema = "Sistema";
}

/// Quien hizo un movimiento de stock: un admin (Id = claim sub de Keycloak) o un componente del sistema (sin Id).
public sealed record StockActor(string Type, string? Id, string Name)
{
    /// Reservas, confirmaciones y liberaciones: llegan por los endpoints internos (client orders-worker), desde la SAGA del
    /// worker, el checkout sincrono o la cancelacion del admin. El pedido queda en OrderId; quien lo cancelo, en su historial.
    public static readonly StockActor Pedidos = new(StockActorTypes.Sistema, null, "Procesamiento de pedidos");

    /// El admin que hace la request, con su usuario y su nombre del token.
    public static StockActor Admin(ClaimsPrincipal user) =>
        new(StockActorTypes.Admin, TokenUser.Id(user), TokenUser.DisplayName(user, fallback: "Admin"));
}
public sealed class StockReservation
{
    public Guid OrderId { get; set; } public int ProductId { get; set; } public int Quantity { get; set; }
    public string Status { get; set; } = "Reservada"; public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class InventarioDbContext(DbContextOptions<InventarioDbContext> options) : DbContext(options)
{
    public DbSet<StockMovement> Movements => Set<StockMovement>();
    public DbSet<StockReservation> Reservations => Set<StockReservation>();
    protected override void OnModelCreating(ModelBuilder m)
    {
        m.HasDefaultSchema("catalogo");   // comparte esquema con Catalogo, pero cada modulo tiene su DbContext
        m.Entity<StockMovement>(e =>
        {
            e.ToTable("StockMovement");
            e.Property(x => x.Reason).HasMaxLength(20);
            e.Property(x => x.ActorType).HasMaxLength(10);
            e.Property(x => x.ActorId).HasMaxLength(64);
            e.Property(x => x.ActorName).HasMaxLength(TokenUser.MaxNameLength);
        });
        m.Entity<StockReservation>(e => { e.ToTable("StockReservation"); e.HasKey(x => new { x.OrderId, x.ProductId }); });
    }
}

/// Valores de StockReservation.Status (los mismos que el CHECK de infra/postgres/init/02-mercadoya-schema.sql).
/// Reservada -> Confirmada (cobro aprobado: el stock quedo vendido) o Liberada (el stock volvio). Confirmada solo pasa a
/// Liberada si el admin cancela el pedido.
public static class ReservationStatuses
{
    public const string Reservada = "Reservada";
    public const string Confirmada = "Confirmada";
    public const string Liberada = "Liberada";
}

public sealed record StockItem(int ProductId, int Quantity);
public sealed record ReserveRequest(Guid OrderId, IReadOnlyList<StockItem> Items);
public enum ReserveResult { Reserved, AlreadyReserved, InsufficientStock }
/// Confirmed = esta llamada la confirmo; AlreadyConfirmed = ya estaba confirmada (repeticion); NotReserved = el pedido no tiene
/// reserva; Released = su stock ya se devolvio y no se puede confirmar.
public enum ConfirmResult { Confirmed, AlreadyConfirmed, NotReserved, Released }

/// PATCH /api/v1/admin/products/{id}/stock. Delta positivo = ingreso de mercaderia, negativo = baja (rotura, conteo, etc.).
/// Se usa delta y no un valor absoluto para no pisar ventas concurrentes.
public sealed record StockAdjustRequest(int Delta);
public sealed record StockAdjustedDto(int ProductId, int Stock);
public enum AdjustOutcome { Adjusted, NotFound, WouldBeNegative }
public sealed record AdjustResult(AdjustOutcome Outcome, int Stock = 0);

/// Un movimiento del historial. StockAfter = stock que quedo despues del movimiento, calculado hacia atras desde el stock
/// actual (asi las filas mas nuevas siempre coinciden con el stock real). ActorId solo viene en los movimientos de un admin.
public sealed record StockMovementDto(long Id, int Delta, string Reason, Guid? OrderId, string ActorType, string? ActorId,
    string ActorName, int StockAfter, DateTimeOffset CreatedAt);
/// GET /api/v1/admin/products/{id}/stock/history: el producto, su stock actual y una pagina de movimientos (los mas nuevos primero).
public sealed record StockHistoryDto(int ProductId, string ProductName, int Stock, IReadOnlyList<StockMovementDto> Items,
    int Page, int PageSize, int Total);

/// Reserva atomica e idempotente: UPDATE ... SET Stock = Stock - n WHERE Stock >= n, todos los items en una transaccion.
/// Cada cambio de stock confirmado avisa al catalogo (ICatalogChangeNotifier) para que su cache no muestre stock viejo.
/// El aviso es opcional: sin el (tests de este servicio) el stock se maneja igual.
public sealed class StockService(InventarioDbContext db, ICatalogChangeNotifier? catalog = null)
{
    public async Task<ReserveResult> ReserveAsync(Guid orderId, IReadOnlyList<StockItem> items, CancellationToken ct)
    {
        if (await db.Reservations.AnyAsync(r => r.OrderId == orderId, ct)) return ReserveResult.AlreadyReserved;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            foreach (var i in items.OrderBy(x => x.ProductId))   // orden fijo: evita interbloqueos con otras compras y con ReleaseAsync
            {
                var rows = await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""UPDATE catalogo."Product" SET "Stock" = "Stock" - {i.Quantity} WHERE "Id" = {i.ProductId} AND "Active" AND "Stock" >= {i.Quantity}""", ct);
                if (rows == 0)
                {
                    await tx.RollbackAsync(ct);
                    // Si otra request del MISMO pedido gano la carrera y ya reservo (reentrega o doble envio), no es falta de stock:
                    // el stock que no alcanza es el que ella ya descontó. Se informa como ya reservado (idempotente).
                    return await db.Reservations.AnyAsync(r => r.OrderId == orderId, ct) ? ReserveResult.AlreadyReserved : ReserveResult.InsufficientStock;
                }
                db.Reservations.Add(new StockReservation { OrderId = orderId, ProductId = i.ProductId, Quantity = i.Quantity });
                db.Movements.Add(StockMovement.By(StockActor.Pedidos, i.ProductId, -i.Quantity, "Venta", orderId));
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            catalog?.CatalogChanged();
            return ReserveResult.Reserved;
        }
        // Reserva concurrente del mismo pedido (PK OrderId+ProductId): ya estaba reservado. Solo la clave repetida significa eso; cualquier
        // otro error al guardar tiene que fallar: informarlo como ya reservado dejaria cobrar un pedido sin stock descontado.
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return ReserveResult.AlreadyReserved;
        }
    }

    /// Confirma la reserva de un pedido cuyo cobro se aprobo: Reservada -> Confirmada. Asi se distingue una reserva en curso de
    /// una venta concretada. No cambia el stock (ya se desconto al reservar) ni registra movimiento. Una sola sentencia
    /// condicional: si llega junto con una liberacion, gana una de las dos y la otra ve el resultado (ver ReleaseAsync).
    public async Task<ConfirmResult> ConfirmAsync(Guid orderId, CancellationToken ct)
    {
        var confirmed = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE catalogo."StockReservation" SET "Status" = 'Confirmada' WHERE "OrderId" = {orderId} AND "Status" = 'Reservada'""", ct);
        if (confirmed > 0) return ConfirmResult.Confirmed;

        // Nada que confirmar: todas las filas de un pedido cambian juntas, asi que tienen el mismo estado.
        var status = await db.Reservations.AsNoTracking().Where(r => r.OrderId == orderId).Select(r => r.Status).FirstOrDefaultAsync(ct);
        return status switch
        {
            null => ConfirmResult.NotReserved,
            ReservationStatuses.Liberada => ConfirmResult.Released,
            _ => ConfirmResult.AlreadyConfirmed,
        };
    }

    /// Libera lo reservado por el pedido. Idempotente Y seguro ante llamadas simultaneas (por ejemplo la cancelacion del admin
    /// junto a la compensacion del worker): una sola sentencia pasa las reservas a Liberada y devuelve el stock solo de las
    /// filas que ella misma cambio, asi que la segunda llamada no encuentra nada que liberar. Leer y despues escribir desde EF
    /// permitia que dos llamadas leyeran "Reservada" a la vez y devolvieran el stock dos veces.
    /// Antes de sumar el stock, locked bloquea los productos en orden de id, el mismo orden de ReserveAsync. Sin eso PostgreSQL los
    /// bloquea en el orden en que los encuentra: una devolucion y una compra de los mismos productos podian quedar esperandose entre
    /// si, la base cortaba una (40P01, interbloqueo) y al admin le fallaba la cancelacion con un 503.
    /// - "Liberacion" (compensacion de la SAGA) devuelve solo reservas en curso (Reservada): nunca deshace una venta confirmada.
    /// - "Cancelacion" (el admin cancela el pedido) devuelve tambien las Confirmada.
    public async Task ReleaseAsync(Guid orderId, string reason, CancellationToken ct)
    {
        var includeConfirmed = reason == "Cancelacion";
        var actor = StockActor.Pedidos;
        var released = await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH released AS (
                UPDATE catalogo."StockReservation" SET "Status" = 'Liberada'
                WHERE "OrderId" = {orderId} AND ("Status" = 'Reservada' OR ({includeConfirmed} AND "Status" = 'Confirmada'))
                RETURNING "ProductId", "Quantity"),
            locked AS (
                SELECT p."Id", r."Quantity" FROM catalogo."Product" p JOIN released r ON r."ProductId" = p."Id"
                ORDER BY p."Id" FOR UPDATE OF p),
            restocked AS (
                UPDATE catalogo."Product" p SET "Stock" = p."Stock" + l."Quantity"
                FROM locked l WHERE p."Id" = l."Id"
                RETURNING p."Id")
            INSERT INTO catalogo."StockMovement" ("ProductId", "Delta", "Reason", "OrderId", "ActorType", "ActorName")
            SELECT "ProductId", "Quantity", {reason}, {orderId}, {actor.Type}, {actor.Name} FROM released
            """, ct);
        if (released > 0) catalog?.CatalogChanged();   // filas = movimientos insertados = productos que recuperaron stock
    }

    public const int MaxAdjustDelta = 100_000;

    /// Ajuste manual del admin: UPDATE atomico (nunca deja stock negativo) + StockMovement 'Ajuste' en la misma transaccion,
    /// firmado por el admin que lo hizo.
    public async Task<AdjustResult> AdjustAsync(int productId, int delta, StockActor admin, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var updated = await db.Database.SqlQuery<int>(
            $"""UPDATE catalogo."Product" SET "Stock" = "Stock" + {delta} WHERE "Id" = {productId} AND "Stock" + {delta} >= 0 RETURNING "Stock" AS "Value" """)
            .ToListAsync(ct);
        if (updated.Count == 0)
        {
            var exists = (await db.Database.SqlQuery<int>($"""SELECT 1 AS "Value" FROM catalogo."Product" WHERE "Id" = {productId}""").ToListAsync(ct)).Count > 0;
            return new AdjustResult(exists ? AdjustOutcome.WouldBeNegative : AdjustOutcome.NotFound);
        }
        db.Movements.Add(StockMovement.By(admin, productId, delta, "Ajuste"));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        catalog?.CatalogChanged();
        return new AdjustResult(AdjustOutcome.Adjusted, updated[0]);
    }

    /// Historial de stock de un producto (activo o no), del movimiento mas nuevo al mas viejo. null si el producto no existe.
    /// El stock despues de cada movimiento se calcula hacia atras desde el stock actual: stock actual menos lo que sumaron los
    /// movimientos posteriores. Todo sale de una sola consulta, asi stock y movimientos son de la misma foto de la base.
    public async Task<StockHistoryDto?> HistoryAsync(int productId, int page, int pageSize, CancellationToken ct)
    {
        // Por Id hay a lo sumo una fila: SingleOrDefault. Con FirstOrDefault, EF no ve el WHERE del SQL y avisa en el log que
        // falta un OrderBy.
        var product = await db.Database.SqlQuery<ProductStockRow>(
            $"""SELECT "Name", "Stock" FROM catalogo."Product" WHERE "Id" = {productId}""").SingleOrDefaultAsync(ct);
        if (product is null) return null;

        var skip = (page - 1) * pageSize;
        var rows = await db.Database.SqlQuery<HistoryRow>($"""
            WITH h AS (
                SELECT m."Id", m."ProductId", m."Delta", m."Reason", m."OrderId", m."ActorType", m."ActorId", m."ActorName", m."CreatedAt",
                       COUNT(*) OVER () AS "Total",
                       COALESCE(SUM(m."Delta") OVER (ORDER BY m."Id" DESC ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING), 0) AS "Later"
                FROM catalogo."StockMovement" m
                WHERE m."ProductId" = {productId})
            SELECT h."Id", h."Delta", h."Reason", h."OrderId", h."ActorType", h."ActorId", h."ActorName", h."CreatedAt",
                   h."Total"::int AS "Total", (p."Stock" - h."Later")::int AS "StockAfter"
            FROM h JOIN catalogo."Product" p ON p."Id" = h."ProductId"
            ORDER BY h."Id" DESC
            OFFSET {skip} LIMIT {pageSize}
            """).ToListAsync(ct);

        // Sin filas en esta pagina no hay de donde leer el total: se cuenta aparte (pagina vacia o producto sin movimientos).
        var total = rows.Count > 0
            ? rows[0].Total
            : await db.Movements.CountAsync(m => m.ProductId == productId, ct);
        var items = rows.Select(r => new StockMovementDto(r.Id, r.Delta, r.Reason, r.OrderId, r.ActorType, r.ActorId, r.ActorName,
            r.StockAfter, r.CreatedAt)).ToList();
        return new StockHistoryDto(productId, product.Name, product.Stock, items, page, pageSize, total);
    }

    private sealed class ProductStockRow
    {
        public string Name { get; set; } = "";
        public int Stock { get; set; }
    }

    private sealed class HistoryRow
    {
        public long Id { get; set; }
        public int Delta { get; set; }
        public string Reason { get; set; } = "";
        public Guid? OrderId { get; set; }
        public string ActorType { get; set; } = "";
        public string? ActorId { get; set; }
        public string ActorName { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
        public int Total { get; set; }
        public int StockAfter { get; set; }
    }
}

public static class InventarioModule
{
    /// Valida el pedido de reserva. Sin esto, una lista vacia o nula daba 500, y un producto repetido chocaba con la clave
    /// (OrderId, ProductId) de la reserva y se informaba como "ya reservado" (200) sin haber reservado nada.
    public static Dictionary<string, string[]> ValidateReserve(ReserveRequest? r)
    {
        var errors = new Dictionary<string, string[]>();
        if (r is null || r.OrderId == Guid.Empty) errors["orderId"] = ["El pedido es obligatorio."];
        if (r?.Items is not { Count: > 0 } items) { errors["items"] = ["La reserva debe tener al menos un producto."]; return errors; }
        if (items.Any(i => i is null || i.ProductId <= 0 || i.Quantity <= 0))
            errors["items"] = ["Cada producto necesita un id valido y una cantidad mayor a 0."];
        else if (items.Select(i => i.ProductId).Distinct().Count() != items.Count)
            errors["items"] = ["Un producto no puede aparecer dos veces en la misma reserva."];
        return errors;
    }

    public static IServiceCollection AddInventarioModule(this IServiceCollection s, string cs) =>
        s.AddDbContext<InventarioDbContext>(o => o.UseNpgsql(cs)).AddScoped<StockService>();

    /// /internal/v1/stock/**: solo el client de servicio orders-worker (claim azp).
    public static IEndpointRouteBuilder MapInventarioInternalEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/internal/v1/stock").RequireAuthorization(Policies.Worker);
        g.MapPost("/reservations", async (ReserveRequest r, StockService s, CancellationToken ct) =>
        {
            if (ValidateReserve(r) is { Count: > 0 } errors) return Results.ValidationProblem(errors);
            return await s.ReserveAsync(r.OrderId, r.Items, ct) == ReserveResult.InsufficientStock
                ? Results.Problem(statusCode: 409, title: "Stock insuficiente") : Results.Ok();
        }).WithTags("Interno - Stock")
          .WithSummary("Reservar stock de un pedido")
          .WithDescription("Uso interno del worker. Descuenta el stock de todos los ítems en una sola transacción y es idempotente por `orderId`: repetirla responde 200 sin descontar de nuevo. Sin stock suficiente responde 409 y no reserva nada.")
          .Produces(StatusCodes.Status200OK)
          .ProducesValidationProblem()
          .ProducesProblem(StatusCodes.Status409Conflict);
        g.MapPost("/reservations/{orderId:guid}/release", async (Guid orderId, StockService s, CancellationToken ct, string? reason = null) =>
        {
            // Motivo del movimiento: Liberacion (compensacion de la SAGA, por defecto) o Cancelacion (el admin cancela un pedido).
            if (reason is not (null or "Liberacion" or "Cancelacion"))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["reason"] = ["El motivo debe ser Liberacion o Cancelacion."] });
            await s.ReleaseAsync(orderId, reason ?? "Liberacion", ct);
            return Results.Ok();
        })
         .WithTags("Interno - Stock")
         .WithSummary("Liberar el stock de un pedido")
         .WithDescription("Uso interno del worker (compensación de la SAGA) y de la cancelación del admin. Devuelve al stock lo reservado por el pedido. Es idempotente: repetirla no devuelve el stock dos veces. `reason` (opcional) es el motivo del movimiento: con `Liberacion` (por defecto) solo vuelven las reservas en curso (`Reservada`), nunca una venta confirmada; con `Cancelacion` también vuelven las `Confirmada`.")
         .Produces(StatusCodes.Status200OK)
         .ProducesValidationProblem();
        g.MapPost("/reservations/{orderId:guid}/confirm", async (Guid orderId, StockService s, CancellationToken ct) =>
            await s.ConfirmAsync(orderId, ct) switch
            {
                ConfirmResult.Confirmed or ConfirmResult.AlreadyConfirmed => Results.Ok(),
                ConfirmResult.NotReserved => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Reserva no encontrada",
                    detail: $"El pedido {orderId} no tiene stock reservado."),
                _ => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Reserva liberada",
                    detail: $"El stock del pedido {orderId} ya se devolvio: no se puede confirmar."),
            })
         .WithTags("Interno - Stock")
         .WithSummary("Confirmar la reserva de un pedido")
         .WithDescription("Uso interno del worker, después de que se aprueba el cobro. Pasa las reservas del pedido de `Reservada` a `Confirmada` (stock vendido). No cambia el stock, que ya se descontó al reservar. Es idempotente: repetirla responde 200. Responde 404 si el pedido no tiene reserva y 409 si su stock ya se liberó.")
         .Produces(StatusCodes.Status200OK)
         .ProducesProblem(StatusCodes.Status404NotFound)
         .ProducesProblem(StatusCodes.Status409Conflict);
        return app;
    }

    public const int DefaultHistoryPageSize = 20;
    public const int MaxHistoryPageSize = 100;

    /// PATCH /api/v1/admin/products/{id}/stock y GET .../stock/history: solo rol admin.
    public static IEndpointRouteBuilder MapInventarioAdminEndpoints(this IEndpointRouteBuilder v1)
    {
        v1.MapPatch("/admin/products/{id:int}/stock", async (int id, StockAdjustRequest r, StockService s, HttpContext http, CancellationToken ct) =>
        {
            // Sin Math.Abs: Math.Abs(int.MinValue) lanza OverflowException y un delta de -2147483648 respondia 500.
            if (r.Delta is 0 or > StockService.MaxAdjustDelta or < -StockService.MaxAdjustDelta)
                return Results.ValidationProblem(new Dictionary<string, string[]>
                    { ["delta"] = [$"El ajuste debe ser distinto de 0 y de hasta {StockService.MaxAdjustDelta} unidades."] });
            var res = await s.AdjustAsync(id, r.Delta, StockActor.Admin(http.User), ct);
            return res.Outcome switch
            {
                AdjustOutcome.Adjusted => Results.Ok(new StockAdjustedDto(id, res.Stock)),
                AdjustOutcome.NotFound => Results.Problem(statusCode: 404, title: "Producto no encontrado", detail: $"No existe el producto {id}."),
                _ => Results.Problem(statusCode: 409, title: "Stock insuficiente", detail: "El ajuste dejaria el stock en negativo."),
            };
        }).RequireAuthorization(Policies.Admin).WithTags("Admin - Productos")
          .WithSummary("Ajustar el stock de un producto")
          .WithDescription("Suma (`delta` positivo) o resta (negativo) unidades y registra un movimiento de stock 'Ajuste' con el admin que lo hizo. `delta` no puede ser 0 ni pasar el máximo permitido, y el stock no puede quedar en negativo (409).")
          .Produces<StockAdjustedDto>(StatusCodes.Status200OK)
          .ProducesValidationProblem()
          .ProducesProblem(StatusCodes.Status404NotFound)
          .ProducesProblem(StatusCodes.Status409Conflict);

        v1.MapGet("/admin/products/{id:int}/stock/history", async (int id, StockService s, CancellationToken ct,
            int page = 1, int pageSize = DefaultHistoryPageSize) =>
        {
            var (p, size) = Paging.Normalize(page, pageSize, DefaultHistoryPageSize, MaxHistoryPageSize);
            return await s.HistoryAsync(id, p, size, ct) is { } history
                ? Results.Ok(history)
                : Results.Problem(statusCode: 404, title: "Producto no encontrado", detail: $"No existe el producto {id}.");
        }).RequireAuthorization(Policies.Admin).WithTags("Admin - Productos")
          .WithSummary("Historial de stock de un producto")
          .WithDescription("Movimientos de stock del producto, del más nuevo al más viejo: cantidad (+ entra, − sale), motivo (`Inicial`, `Ajuste`, `Venta`, `Liberacion` o `Cancelacion`), pedido, quién lo hizo (`Admin` con su usuario o `Sistema`) y el stock que quedó después. Incluye el stock actual. `pageSize` admite hasta 100.")
          .Produces<StockHistoryDto>(StatusCodes.Status200OK)
          .ProducesProblem(StatusCodes.Status404NotFound);
        return v1;
    }
}
