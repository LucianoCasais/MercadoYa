using MercadoYa.Modules.Pedidos;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace MercadoYa.Tests;

/// Restricciones de importes y cantidades de pedidos.Order / pedidos.OrderItem (B5) y sus indices, contra PostgreSQL real.
/// La API ya rechaza estos casos con 400 antes de guardar: la tabla es la ultima barrera si alguien escribe por SQL u otro servicio.
[Collection("postgres")]
[Trait("Category", "Integracion")]
public sealed class OrderTableRulesTests(PostgresFixture pg)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private PedidosDbContext NewDb() => new(new DbContextOptionsBuilder<PedidosDbContext>().UseNpgsql(pg.ConnectionString).Options);

    private async Task<string?> InsertOrderAsync(Guid id, long totalCents)
    {
        await using var db = NewDb();
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO pedidos."Order" ("Id","UserId","Status","TotalCents","IdempotencyKey","DeliveryMethod","ContactPhone","ContactEmail")
                VALUES ({id}, 'u-reglas', 'Confirmado', {totalCents}, {Guid.NewGuid().ToString("N")}, 'Retiro', {OrderSamples.Phone}, {OrderSamples.Email})
                """, Ct);
            return null;
        }
        catch (PostgresException ex) { return ex.SqlState; }
    }

    private async Task<string?> InsertItemAsync(Guid orderId, int quantity)
    {
        await using var db = NewDb();
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO pedidos."OrderItem" ("OrderId","ProductId","ProductName","UnitPriceCents","Quantity")
                VALUES ({orderId}, 1, 'Producto de prueba', 1000, {quantity})
                """, Ct);
            return null;
        }
        catch (PostgresException ex) { return ex.SqlState; }
    }

    [Theory]
    [InlineData(1L, null)]
    [InlineData(long.MaxValue, null)]
    [InlineData(0L, PostgresErrorCodes.CheckViolation)]      // un pedido sin importe no existe: cada linea cuesta mas de 0
    [InlineData(-1L, PostgresErrorCodes.CheckViolation)]
    public async Task El_total_del_pedido_debe_ser_mayor_que_cero(long total, string? esperado)
    {
        Assert.Equal(esperado, await InsertOrderAsync(Guid.NewGuid(), total));
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(CheckoutService.MaxQuantityPerLine, null)]                                 // el maximo que acepta la API entra en la tabla
    [InlineData(CheckoutService.MaxQuantityPerLine + 1, PostgresErrorCodes.CheckViolation)] // y un uno mas, no
    [InlineData(0, PostgresErrorCodes.CheckViolation)]
    [InlineData(-3, PostgresErrorCodes.CheckViolation)]
    public async Task La_cantidad_de_una_linea_va_de_1_al_maximo_de_la_API(int cantidad, string? esperado)
    {
        var orderId = Guid.NewGuid();
        Assert.Null(await InsertOrderAsync(orderId, 1000));
        Assert.Equal(esperado, await InsertItemAsync(orderId, cantidad));
    }

    [Fact]
    public async Task El_listado_del_admin_tiene_indice_por_fecha_y_no_quedan_indices_sin_uso()
    {
        await using var conn = new NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var cmd = new NpgsqlCommand("""SELECT indexname FROM pg_indexes WHERE schemaname = 'pedidos' AND tablename = 'Order'""", conn);
        var names = new List<string>();
        await using (var r = await cmd.ExecuteReaderAsync(Ct))
            while (await r.ReadAsync(Ct)) names.Add(r.GetString(0));

        Assert.Contains("ix_order_createdat", names);   // listado del panel sin filtro (ORDER BY CreatedAt DESC, Id)
        Assert.Contains("ix_order_status", names);      // listado del panel filtrado por estado
        Assert.Contains("ix_order_pending", names);     // barredor del worker: pedidos Pendiente sin publicar
        Assert.Contains("ix_order_stockrelease", names);   // barredor del worker: cancelaciones con el stock pendiente
        Assert.DoesNotContain("ix_order_user", names);  // ninguna consulta lista pedidos por usuario
    }
}
