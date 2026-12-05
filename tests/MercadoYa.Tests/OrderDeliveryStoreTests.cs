using MercadoYa.Modules.Pedidos;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace MercadoYa.Tests;

/// Datos de entrega y contacto (B4) contra PostgreSQL real: se guardan y se leen, y la tabla pedidos."Order" rechaza (CHECK) lo que la
/// API tambien rechaza, para que las dos capas no se contradigan: lo que la API acepta nunca debe fallar al guardarse.
[Collection("postgres")]
[Trait("Category", "Integracion")]
public sealed class OrderDeliveryStoreTests(PostgresFixture pg)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private PedidosDbContext NewDb() => new(new DbContextOptionsBuilder<PedidosDbContext>().UseNpgsql(pg.ConnectionString).Options);

    /// Inserta con SQL directo y devuelve el SqlState del error (null si entro).
    private async Task<string?> RawInsertAsync(string method, string? address, string? phone, string? email)
    {
        await using var db = NewDb();
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO pedidos."Order" ("Id","UserId","Status","TotalCents","IdempotencyKey","DeliveryMethod","DeliveryAddress","ContactPhone","ContactEmail")
                VALUES ({Guid.NewGuid()}, 'u-entrega', 'Pendiente', 1000, {Guid.NewGuid().ToString("N")}, {method}, CAST({address} AS varchar), {phone}, {email})
                """, Ct);
            return null;
        }
        catch (PostgresException ex) { return ex.SqlState; }
    }

    [Theory]
    [InlineData("Retiro", null, "11 5555-1234", "cliente@mercadoya.local")]
    [InlineData("Envio", "Av. Siempre Viva 742, Springfield", "+54 9 11 5555-1234", "nombre.apellido@dominio.com.ar")]
    [InlineData("Envio", "12345", "(011) 4555-1234", "a@b.co")]
    public async Task Los_datos_de_entrega_se_guardan_y_se_leen_igual(string method, string? address, string phone, string email)
    {
        var d = DeliveryInfo.Parse(method, address, phone, email, out var error);
        Assert.Null(error);
        var order = new Order { UserId = "u-entrega", IdempotencyKey = Guid.NewGuid().ToString("N"), TotalCents = 1000 };
        order.SetDelivery(d!);

        await using (var db = NewDb()) Assert.True(await new EfOrderRepository(db).TryAddAsync(order, Ct));

        await using var read = NewDb();
        var saved = await new EfOrderRepository(read).FindByIdAsync("u-entrega", order.Id, Ct);
        Assert.Equal(d!.Method, saved!.DeliveryMethod);
        Assert.Equal(d.Address, saved.DeliveryAddress);
        Assert.Equal(d.Phone, saved.ContactPhone);
        Assert.Equal(d.Email, saved.ContactEmail);
    }

    [Fact]
    public async Task Los_limites_que_la_API_acepta_tambien_los_acepta_la_tabla()
    {
        var address200 = new string('a', 200);
        var email150 = new string('a', 150 - "@x.co".Length) + "@x.co";
        var phone30 = "+1 2 3 4 5 6 7 8 9 0 1 2 3 4 5";
        foreach (var (method, address, phone, email) in new[] { ("Envio", address200, phone30, email150), ("Retiro", (string?)null, "12345678", "a@b.co"), ("Retiro", null, "123456789012345", "a@b.co") })
        {
            Assert.NotNull(DeliveryInfo.Parse(method, address, phone, email, out _));
            Assert.Null(await RawInsertAsync(method, address, phone, email));
        }
    }

    public static TheoryData<string, string?, string?, string?> Invalidos => new()
    {
        { "Correo", null, "11 5555-1234", "a@b.co" },                    // forma de entrega que no existe
        { "Envio", null, "11 5555-1234", "a@b.co" },                     // envio sin direccion
        { "Envio", "Av 1", "11 5555-1234", "a@b.co" },                   // direccion muy corta
        { "Envio", "      ", "11 5555-1234", "a@b.co" },                 // direccion solo de espacios
        { "Retiro", "Calle 12345", "11 5555-1234", "a@b.co" },           // retiro con direccion
        { "Retiro", null, "1234567", "a@b.co" },                         // 7 digitos
        { "Retiro", null, "1234567890123456", "a@b.co" },                // 16 digitos
        { "Retiro", null, "abc12345678", "a@b.co" },                     // letras
        { "Retiro", null, "11 5555-1234 int 5", "a@b.co" },              // texto
        { "Retiro", null, "11+55551234", "a@b.co" },                     // + que no esta al principio
        { "Retiro", null, "", "a@b.co" },                                // telefono vacio
        { "Retiro", null, "11 5555-1234", "sin-arroba" },
        { "Retiro", null, "11 5555-1234", "a@b" },
        { "Retiro", null, "11 5555-1234", "a b@c.com" },
        { "Retiro", null, "11 5555-1234", "@x.com" },
        { "Retiro", null, "11 5555-1234", "" },
    };

    [Theory]
    [MemberData(nameof(Invalidos))]
    public async Task La_tabla_rechaza_los_datos_de_entrega_incoherentes(string method, string? address, string? phone, string? email) =>
        Assert.Equal(PostgresErrorCodes.CheckViolation, await RawInsertAsync(method, address, phone, email));

    [Fact]
    public async Task La_API_y_la_tabla_rechazan_lo_mismo()
    {
        // Todo lo invalido de la tabla que se puede expresar en la API (el retiro con direccion se ignora, no se rechaza) tambien lo rechaza DeliveryInfo.
        foreach (var row in Invalidos)
        {
            var (method, address, phone, email) = ((string)row[0], (string?)row[1], (string?)row[2], (string?)row[3]);
            if (method == "Retiro" && !string.IsNullOrEmpty(address)) continue;
            Assert.Null(DeliveryInfo.Parse(method, address, phone, email, out _));
        }
    }

    [Fact]
    public async Task Los_textos_que_exceden_la_columna_se_rechazan()
    {
        // La API ya los frena antes (maximos de 200, 30 y 150); si algo se le escapara, la columna varchar lo rechaza.
        Assert.Equal(PostgresErrorCodes.StringDataRightTruncation, await RawInsertAsync("Envio", new string('a', 201), "11 5555-1234", "a@b.co"));
        Assert.Equal(PostgresErrorCodes.StringDataRightTruncation, await RawInsertAsync("Retiro", null, "+1 2 3 4 5 6 7 8 9 0 1 2 3 4  5", "a@b.co"));
        Assert.Equal(PostgresErrorCodes.StringDataRightTruncation, await RawInsertAsync("Retiro", null, "11 5555-1234", new string('a', 150) + "@x.co"));
    }
}
