using MercadoYa.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MercadoYa.Modules.Pedidos;

public sealed class PedidosDbContext(DbContextOptions<PedidosDbContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
    protected override void OnModelCreating(ModelBuilder m)
    {
        m.HasDefaultSchema("pedidos");
        m.Entity<Order>(e =>
        {
            e.ToTable("Order");
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(12);
            e.Property(x => x.Reason).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.BuyerName).HasMaxLength(BuyerInfo.MaxLength);
            e.Property(x => x.DeliveryMethod).HasConversion<string>().HasMaxLength(10);
            e.Property(x => x.DeliveryAddress).HasMaxLength(DeliveryInfo.MaxAddressLength);
            e.Property(x => x.ContactPhone).HasMaxLength(DeliveryInfo.MaxPhoneLength);
            e.Property(x => x.ContactEmail).HasMaxLength(DeliveryInfo.MaxEmailLength);
            e.HasIndex(x => new { x.UserId, x.IdempotencyKey }).IsUnique();
            e.HasMany(x => x.Items).WithOne().HasForeignKey(i => i.OrderId);
            e.HasMany(x => x.History).WithOne().HasForeignKey(h => h.OrderId);
        });
        m.Entity<OrderStatusChange>(e =>
        {
            e.ToTable("OrderStatusHistory");
            e.Property(x => x.FromStatus).HasConversion<string>().HasMaxLength(12);
            e.Property(x => x.ToStatus).HasConversion<string>().HasMaxLength(12);
            e.Property(x => x.Reason).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.ActorType).HasConversion<string>().HasMaxLength(10);
            e.Property(x => x.ActorName).HasMaxLength(OrderActor.MaxNameLength);
            e.Property(x => x.ActorId).HasMaxLength(OrderActor.MaxIdLength);
            e.Property(x => x.Note).HasMaxLength(OrderActor.MaxNoteLength);
        });
        m.Entity<OrderItem>(e => { e.ToTable("OrderItem"); e.HasKey(x => new { x.OrderId, x.ProductId }); });
    }
}

/// Persistencia de pedidos con EF Core. La unicidad de (UserId, IdempotencyKey) la garantiza el indice unico de la BD.
public sealed class EfOrderRepository(PedidosDbContext db) : IOrderRepository, IAdminOrderRepository, ISagaOrderStore, IPendingOrderStore, IPendingStockReleaseStore
{
    public Task<Order?> FindByKeyAsync(string userId, string idempotencyKey, CancellationToken ct) =>
        db.Orders.Include(o => o.Items).FirstOrDefaultAsync(o => o.UserId == userId && o.IdempotencyKey == idempotencyKey, ct);

    public Task<Order?> FindByIdAsync(string userId, Guid orderId, CancellationToken ct) =>
        db.Orders.AsNoTracking().Include(o => o.Items).FirstOrDefaultAsync(o => o.Id == orderId && o.UserId == userId, ct);

    public async Task<bool> TryAddAsync(Order order, CancellationToken ct)
    {
        db.Orders.Add(order);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();   // el pedido no se guardo: se descarta del contexto
            return false;
        }
    }

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    // ---- ISagaOrderStore (worker: SAGA del checkout) ----
    public Task<Order?> FindForSagaAsync(Guid orderId, CancellationToken ct) =>
        db.Orders.AsNoTracking().Include(o => o.Items).FirstOrDefaultAsync(o => o.Id == orderId, ct);

    /// Una sola sentencia atomica: solo cambia el estado si el pedido sigue Pendiente. Con dos workers (o un mensaje duplicado)
    /// exactamente uno ve "1 fila afectada"; el otro ve 0 y no hace nada mas. El mismo comando anota el cambio en el historial
    /// (INSERT sobre las filas que devolvio el UPDATE): quien no gana la carrera no deja ninguna fila, y el estado y su historial
    /// no pueden quedar desparejos. Las filas afectadas que se cuentan son las del INSERT: 1 = este proceso lo finalizo.
    public async Task<bool> TryFinalizeAsync(Guid orderId, OrderStatus to, RejectionReason? reason, CancellationToken ct)
    {
        var status = to.ToString();
        var why = reason?.ToString();
        var actorType = OrderActor.Saga.Type.ToString();   // ActorId y Note quedan NULL: lo hizo el sistema
        var actorName = OrderActor.Saga.Name;
        var rows = await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH changed AS (
                UPDATE pedidos."Order" SET "Status" = {status}, "Reason" = {why}, "UpdatedAt" = now()
                WHERE "Id" = {orderId} AND "Status" = 'Pendiente'
                RETURNING "Id")
            INSERT INTO pedidos."OrderStatusHistory" ("OrderId", "FromStatus", "ToStatus", "Reason", "ActorType", "ActorName")
            SELECT "Id", 'Pendiente', CAST({status} AS varchar), CAST({why} AS varchar), CAST({actorType} AS varchar), CAST({actorName} AS varchar)
            FROM changed
            """, ct);
        return rows == 1;
    }

    // ---- IPendingOrderStore (barredor del worker) ----
    /// Una sola sentencia: elige con FOR UPDATE SKIP LOCKED y marca PublishedAt = now(). Dos barredores a la vez no reciben el
    /// mismo pedido (el segundo se salta las filas que el primero ya bloqueo). Se usa Npgsql directo: EF Core no compone un
    /// UPDATE ... RETURNING dentro de una consulta.
    public async Task<IReadOnlyList<Guid>> ClaimStaleAsync(TimeSpan olderThan, int limit, CancellationToken ct)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE pedidos."Order" SET "PublishedAt" = now()
            WHERE "Id" IN (
                SELECT "Id" FROM pedidos."Order"
                WHERE "Status" = 'Pendiente' AND "PublishedAt" < now() - @age
                ORDER BY "PublishedAt"
                LIMIT @limit
                FOR UPDATE SKIP LOCKED)
            RETURNING "Id"
            """;
        cmd.Parameters.Add(new NpgsqlParameter("age", NpgsqlTypes.NpgsqlDbType.Interval) { Value = olderThan });
        cmd.Parameters.Add(new NpgsqlParameter("limit", NpgsqlTypes.NpgsqlDbType.Integer) { Value = limit });
        var ids = new List<Guid>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) ids.Add(reader.GetGuid(0));
        return ids;
    }

    // ---- IPendingStockReleaseStore (worker: terminar las cancelaciones que quedaron con el stock sin liberar) ----
    public async Task<IReadOnlyList<Guid>> ListPendingStockReleasesAsync(int limit, CancellationToken ct) =>
        await db.Orders.AsNoTracking().Where(o => o.StockReleasePending).OrderBy(o => o.UpdatedAt).Select(o => o.Id).Take(limit).ToListAsync(ct);

    /// Una sola sentencia condicional: con dos workers a la vez, uno ve "1 fila" y el otro 0. Liberar dos veces es inocuo (Inventario es
    /// idempotente), asi que no hace falta reclamar el pedido antes de llamar a Inventario.
    public async Task<bool> MarkStockReleasedAsync(Guid orderId, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE pedidos."Order" SET "StockReleasePending" = false
            WHERE "Id" = {orderId} AND "StockReleasePending"
            """, ct) == 1;

    // ---- IAdminOrderRepository (panel de admin: pedidos de cualquier usuario) ----
    public async Task<(IReadOnlyList<Order> Items, int Total)> ListAsync(OrderStatus? status, int page, int pageSize, CancellationToken ct)
    {
        var q = db.Orders.AsNoTracking().AsQueryable();
        if (status is { } s) q = q.Where(o => o.Status == s);
        var total = await q.CountAsync(ct);
        var items = await q.Include(o => o.Items).OrderByDescending(o => o.CreatedAt).ThenBy(o => o.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return (items, total);
    }

    public Task<Order?> FindAsync(Guid orderId, CancellationToken ct) =>
        db.Orders.Include(o => o.Items).FirstOrDefaultAsync(o => o.Id == orderId, ct);

    /// BEGIN; SET LOCAL lock_timeout; SELECT ... FOR UPDATE; leer el pedido (ya con el estado vigente). La transaccion queda abierta
    /// hasta CommitAsync o hasta liberar el resultado: el segundo cambio sobre el mismo pedido espera en el FOR UPDATE.
    /// Solo bloquea pedidos Confirmados que cambia el admin; la SAGA actualiza pedidos Pendiente, asi que no se cruzan.
    public async Task<IOrderChange?> BeginChangeAsync(Guid orderId, CancellationToken ct)
    {
        var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '30s'", ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT "Id" FROM pedidos."Order" WHERE "Id" = {orderId} FOR UPDATE""", ct);
            var order = await db.Orders.Include(o => o.Items).FirstOrDefaultAsync(o => o.Id == orderId, ct);   // lectura nueva: ve lo que dejo el cambio anterior
            if (order is null)
            {
                await tx.DisposeAsync();
                return null;
            }
            return new EfOrderChange(db, tx, order);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            await tx.DisposeAsync();
            throw new OrderBusyException(ex);
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }

    private sealed class EfOrderChange(PedidosDbContext db, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx, Order order) : IOrderChange
    {
        public Order Order => order;

        public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);   // dentro de la transaccion abierta: la base valida los CHECK ahora

        public async Task CommitAsync(CancellationToken ct)
        {
            await db.SaveChangesAsync(ct);   // sin cambios pendientes no hace nada; guarda lo que falte si no se llamo a SaveAsync
            await tx.CommitAsync(ct);
        }

        public ValueTask DisposeAsync() => tx.DisposeAsync();   // sin commit: rollback y se suelta el bloqueo
    }

    public async Task<IReadOnlyList<OrderStatusChange>?> HistoryAsync(Guid orderId, CancellationToken ct)
    {
        if (!await db.Orders.AsNoTracking().AnyAsync(o => o.Id == orderId, ct)) return null;
        return await db.Set<OrderStatusChange>().AsNoTracking().Where(h => h.OrderId == orderId)
            .OrderBy(h => h.Id).ToListAsync(ct);   // el Id crece con cada fila: es el orden real de escritura, sin depender de relojes
    }
}

public static class PedidosModule
{
    /// Registra el modulo con los FAKES de stock y pago como valor inicial (los usan los tests). La API y el worker registran los clientes
    /// reales de IStockClient (HttpStockClient) e IPaymentGateway / IPaymentRefunds (gRPC) DESPUES de esta llamada: la ultima registracion gana.
    public static IServiceCollection AddPedidosModule(this IServiceCollection s, string cs) =>
        s.AddDbContext<PedidosDbContext>(o => o.UseNpgsql(cs))
         .AddScoped<IOrderRepository, EfOrderRepository>()
         .AddScoped<IAdminOrderRepository, EfOrderRepository>()
         .AddScoped<AdminOrderService>()
         .AddScoped<ISagaOrderStore, EfOrderRepository>()
         .AddScoped<IPendingOrderStore, EfOrderRepository>()
         .AddScoped<IPendingStockReleaseStore, EfOrderRepository>()
         .AddSingleton(PendingOrderPolicy.Default)   // el worker lo reemplaza con PendingOrderPolicy.From(config)
         .AddScoped<OrderSagaProcessor>()
         .AddScoped<IStockClient, FakeStockClient>()
         .AddScoped<IPaymentGateway, FakePaymentGateway>()
         .AddScoped<IPaymentRefunds, FakePaymentRefunds>();
    // CheckoutService NO se registra aca: necesita IProductLookup (el catalogo), que solo existe en la API, y el worker (que tambien llama a
    // AddPedidosModule) no compra. Registrarlo en el worker rompia su arranque en Development, donde .NET valida las dependencias al construir.
    // La API lo registra en su Program.cs, junto con IProductLookup.

    /// Endpoints de pedidos: POST /orders (Checkout:Mode = Sync o Async), GET /orders/{id} (seguimiento) y los de administracion de pedidos.
    public static IEndpointRouteBuilder MapPedidosEndpoints(this IEndpointRouteBuilder v1) => v1.MapCheckoutEndpoints().MapAdminOrderEndpoints();
}
