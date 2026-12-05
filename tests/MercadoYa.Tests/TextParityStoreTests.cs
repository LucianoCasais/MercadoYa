using MercadoYa.Modules.Pedidos;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MercadoYa.Tests;

/// Paridad entre lo que valida la API y lo que guarda la tabla, con textos dificiles (emojis, espacios raros, NUL, unidades sueltas).
/// La propiedad que se comprueba: si la API ACEPTA un texto, PostgreSQL tambien lo guarda. Que la API rechace algo que la base aceptaria
/// no es un error (es mas estricta), pero lo contrario termina en un 500, y si antes se devolvio un cobro, en un estado a medias.
/// Se usan Fact con listas (y no Theory) porque estos textos incluyen NUL y unidades UTF-16 sueltas, que no sobreviven a la
/// serializacion de los datos de un Theory.
[Collection("postgres")]
[Trait("Category", "Integracion")]
public sealed class TextParityStoreTests(PostgresFixture pg)
{
    private static string Smiles(int n) => string.Concat(Enumerable.Repeat("🙂", n));
    private static string Houses(int n) => string.Concat(Enumerable.Repeat("🏠", n));
    private static string Lone => ((char)0xD83D).ToString();   // unidad UTF-16 suelta: no es UTF-8 valido

    /// Textos para notas y direcciones: bordes de largo (en caracteres y en unidades), espacios y controles.
    private static IEnumerable<string> FreeText() =>
    [
        "", " ", "a", "ab", "abc", "abcd", "abcde", "  abc  ", "\tabc\t", "\n\nabc\n", "a\nb\nc", "linea 1\r\nlinea 2",
        "🙂", "🙂🙂", "🙂🙂🙂", Houses(3), Houses(4), Houses(5), Smiles(100), Smiles(199), Smiles(200), Smiles(201), Smiles(400),
        new string('x', 199), new string('x', 200), new string('x', 201),
        "ab ", "  abc", " abc ", "​abc", "a​​b", "\u0085abc\u0085",   // espacios Unicode y de ancho cero
        "é́́", "日本語", "Ñandú 742 piso 3º", "𝔘𝔫𝔦𝔠𝔬𝔡𝔢",                                       // combinados y planos altos
        "a\0bc", "\0\0\0", "abc\0", "a\u0001bc", "a\u001Fbc", "a\u007Fbc", "a" + Lone + "bc", Lone + Lone + Lone, "abc" + Lone,
    ];

    private static IEnumerable<string> Emails() =>
    [
        "a@b.co", "cliente@mercadoya.local", "nombre.apellido+tag@dominio.com.ar", "  a@b.co  ", "ñandú@b.co", "🙂@b.co", "a@🙂.co",
        "a​@b.co", "a@b.c o", "a b@c.co", "a@b .co", "a\t@b.co", "a\n@b.co", "a b@c.co", "a\u0085b@c.co", "a b@c.co",
        "a@@b.co", "a@b", "@b.co", "a@.co", "a@b.", "", "   ", new string('a', 140) + "@b.co", new string('a', 150) + "@b.co",
        Smiles(100) + "@b.co", Smiles(150) + "@b.co", "a\0@b.co", "a@b\0.co", "a@b.co" + Lone, "a\u0001@b.co",
    ];

    private static IEnumerable<string> Phones() =>
    [
        "11 5555-1234", "+54 11 5555-1234", "(011) 5555-1234", "1234567", "12345678", "123456789012345", "1234567890123456", "+1234567890123456",
        "++12345678", "12345678+", "12 34 56 78", "  11 5555-1234  ", "11 5555-1234\n", "１１５５５５１２３４", "1155551234\0", "1155 5551234",
        "٠١٢٣٤٥٦٧٨٩", "11.5555.1234", "11 5555-1234 int 5", new string('1', 30), "+" + new string('1', 15) + new string(' ', 14), new string(' ', 31) + "12345678",
    ];

    private PedidosDbContext NewDb() => new(new DbContextOptionsBuilder<PedidosDbContext>().UseNpgsql(pg.ConnectionString).Options);

    /// Describe un texto con sus codigos, legible aunque tenga NUL o unidades sueltas.
    private static string Show(string s) => s.Length <= 12 ? string.Join(' ', s.Select(c => $"U+{(int)c:X4}")) : $"({s.Length} unidades) {string.Join(' ', s.Take(6).Select(c => $"U+{(int)c:X4}"))} ...";

    private static string Describe(Exception e) => $"{e.GetType().Name}: {e.Message.Split('\n')[0]}";

    private async Task<string?> TryAsync(Func<PedidosDbContext, Task> action)
    {
        try
        {
            await using var db = NewDb();
            await action(db);
            return null;
        }
        catch (Exception e) { return Describe(e); }
    }

    private async Task<Guid> NewConfirmedOrderAsync()
    {
        var id = Guid.NewGuid();
        await using var db = NewDb();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO pedidos."Order" ("Id","UserId","Status","TotalCents","IdempotencyKey","DeliveryMethod","ContactPhone","ContactEmail")
            VALUES ({id}, 'u-paridad', 'Confirmado', 1000, {Guid.NewGuid().ToString("N")}, 'Retiro', {OrderSamples.Phone}, {OrderSamples.Email})
            """);
        return id;
    }

    private Task<string?> InsertHistoryAsync(Guid orderId, string note) => TryAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
        INSERT INTO pedidos."OrderStatusHistory" ("OrderId","FromStatus","ToStatus","ActorType","ActorName","ActorId","Note")
        VALUES ({orderId}, 'Confirmado', 'Cancelado', 'Admin', 'Admin de prueba', 'sub-paridad', {note})
        """));

    private Task<string?> InsertOrderAsync(DeliveryInfo d) => TryAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
        INSERT INTO pedidos."Order" ("Id","UserId","Status","TotalCents","IdempotencyKey","DeliveryMethod","DeliveryAddress","ContactPhone","ContactEmail")
        VALUES ({Guid.NewGuid()}, 'u-paridad', 'Confirmado', 1000, {Guid.NewGuid().ToString("N")}, {d.Method.ToString()}, {d.Address}, {d.Phone}, {d.Email})
        """));

    // ---- la API acepta => la tabla guarda ----

    [Fact]
    public async Task Toda_nota_que_acepta_la_API_la_guarda_la_tabla()
    {
        var order = await NewConfirmedOrderAsync();
        var failures = new List<string>();
        var accepted = 0;
        foreach (var s in FreeText())
        {
            if (!AdminOrderService.TryCleanNote(s, out var clean, out _) || clean is null) continue;
            accepted++;
            if (await InsertHistoryAsync(order, clean) is { } error) failures.Add($"{Show(s)} -> {error}");
        }
        Assert.True(accepted >= 10, "la lista de pruebas deberia incluir varias notas validas");
        Assert.Empty(failures);
    }

    [Fact]
    public async Task Toda_direccion_que_acepta_la_API_la_guarda_la_tabla()
    {
        var failures = new List<string>();
        var accepted = 0;
        foreach (var s in FreeText())
        {
            var info = DeliveryInfo.Parse("Envio", s, OrderSamples.Phone, OrderSamples.Email, out _);
            if (info is null) continue;
            accepted++;
            if (await InsertOrderAsync(info) is { } error) failures.Add($"{Show(s)} -> {error}");
        }
        Assert.True(accepted >= 10);
        Assert.Empty(failures);
    }

    [Fact]
    public async Task Todo_email_que_acepta_la_API_lo_guarda_la_tabla()
    {
        var failures = new List<string>();
        var accepted = 0;
        foreach (var s in Emails())
        {
            var info = DeliveryInfo.Parse("Retiro", null, OrderSamples.Phone, s, out _);
            if (info is null) continue;
            accepted++;
            if (await InsertOrderAsync(info) is { } error) failures.Add($"{Show(s)} -> {error}");
        }
        Assert.True(accepted >= 5);
        Assert.Empty(failures);
    }

    [Fact]
    public async Task Todo_telefono_que_acepta_la_API_lo_guarda_la_tabla()
    {
        var failures = new List<string>();
        var accepted = 0;
        foreach (var s in Phones())
        {
            var info = DeliveryInfo.Parse("Retiro", null, s, OrderSamples.Email, out _);
            if (info is null) continue;
            accepted++;
            if (await InsertOrderAsync(info) is { } error) failures.Add($"{Show(s)} -> {error}");
        }
        Assert.True(accepted >= 5);
        Assert.Empty(failures);
    }

    // ---- los casos de largo que motivaron esta prueba: la tabla los rechaza, asi que la API tiene que rechazarlos tambien ----

    [Fact]
    public async Task La_tabla_rechaza_los_casos_que_la_API_ya_no_deja_pasar()
    {
        var order = await NewConfirmedOrderAsync();
        // Nota de 2 emojis (la API contaba 4 unidades y pasaba el minimo de 3).
        Assert.NotNull(await InsertHistoryAsync(order, "🙂🙂"));
        Assert.False(AdminOrderService.TryCleanNote("🙂🙂", out _, out _));
        // Nota de 2 caracteres al entregar: el CHECK de la nota no distingue entre cancelar y entregar.
        Assert.NotNull(await InsertHistoryAsync(order, "ok"));
        Assert.False(AdminOrderService.TryCleanNote("ok", out _, out _));
        // Direccion de 3 emojis (la API contaba 6 unidades y pasaba el minimo de 5).
        var address = Houses(3);
        Assert.NotNull(await TryAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO pedidos."Order" ("Id","UserId","Status","TotalCents","IdempotencyKey","DeliveryMethod","DeliveryAddress","ContactPhone","ContactEmail")
            VALUES ({Guid.NewGuid()}, 'u-paridad', 'Confirmado', 1000, {Guid.NewGuid().ToString("N")}, 'Envio', {address}, {OrderSamples.Phone}, {OrderSamples.Email})
            """)));
        Assert.Null(DeliveryInfo.Parse("Envio", address, OrderSamples.Phone, OrderSamples.Email, out _));
        // NUL: PostgreSQL no guarda un texto con U+0000.
        Assert.NotNull(await InsertHistoryAsync(order, "mo\0tivo"));
        Assert.False(AdminOrderService.TryCleanNote("mo\0tivo", out _, out _));
    }
}
