using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MercadoYa.Tests;

public class CheckoutServiceTests
{
    // ---- dobles de prueba (sin base de datos) ----
    private sealed class InMemoryOrders : IOrderRepository
    {
        public List<Order> Saved { get; } = [];
        public Task<Order?> FindByKeyAsync(string userId, string key, CancellationToken ct) =>
            Task.FromResult(Saved.FirstOrDefault(o => o.UserId == userId && o.IdempotencyKey == key));
        public Task<Order?> FindByIdAsync(string userId, Guid orderId, CancellationToken ct) =>
            Task.FromResult(Saved.FirstOrDefault(o => o.Id == orderId && o.UserId == userId));
        public Task<bool> TryAddAsync(Order order, CancellationToken ct)
        {
            if (Saved.Any(o => o.UserId == order.UserId && o.IdempotencyKey == order.IdempotencyKey)) return Task.FromResult(false);
            Saved.Add(order);
            return Task.FromResult(true);
        }
        public Task SaveAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StubProducts(params ProductInfo[] items) : IProductLookup
    {
        public Task<IReadOnlyDictionary<int, ProductInfo>> GetAsync(IReadOnlyCollection<int> ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<int, ProductInfo>>(items.Where(p => ids.Contains(p.Id)).ToDictionary(p => p.Id));
    }

    private sealed class ScriptedStock(StockReserveOutcome outcome = StockReserveOutcome.Reserved, bool throwOnReserve = false, bool timeoutOnReserve = false) : IStockClient
    {
        public int Reserves { get; private set; }
        public int Releases { get; private set; }
        public int Confirms { get; private set; }
        public bool ThrowOnConfirm { get; set; }
        public Task<StockConfirmOutcome> ConfirmAsync(Guid orderId, CancellationToken ct)
        {
            Confirms++;
            if (ThrowOnConfirm) throw new HttpRequestException("stock caido");
            return Task.FromResult(StockConfirmOutcome.Confirmed);
        }
        public Task<StockReserveOutcome> ReserveAsync(Guid orderId, IReadOnlyList<OrderLineRequest> items, CancellationToken ct)
        {
            Reserves++;
            if (throwOnReserve) throw new InvalidOperationException("stock caido");
            // Timeout del HttpClient (5 s): TaskCanceledException aunque nadie haya cancelado la request.
            if (timeoutOnReserve) throw new TaskCanceledException("timeout", new TimeoutException());
            return Task.FromResult(outcome);
        }
        public Task ReleaseAsync(Guid orderId, CancellationToken ct) { Releases++; return Task.CompletedTask; }
    }

    private sealed class ScriptedPayments(PaymentOutcome outcome = PaymentOutcome.Approved, bool throwOnCharge = false, bool timeoutOnCharge = false) : IPaymentGateway
    {
        public int Charges { get; private set; }
        public Task<PaymentResult> ChargeAsync(Guid orderId, long amountCents, CancellationToken ct)
        {
            Charges++;
            if (throwOnCharge) throw new InvalidOperationException("payments caido");
            if (timeoutOnCharge) throw new TaskCanceledException("timeout", new TimeoutException());
            return Task.FromResult(new PaymentResult(outcome));
        }
    }

    private static readonly ProductInfo Yerba = new(1, "Yerba mate 1 kg", 480000, true);
    private static readonly ProductInfo Cafe = new(2, "Cafe molido 250 g", 520000, true);
    private static readonly ProductInfo Baja = new(3, "Producto dado de baja", 100000, false);

    private static CheckoutService Build(IOrderRepository orders, ScriptedStock stock, ScriptedPayments payments) =>
        new(new StubProducts(Yerba, Cafe, Baja), stock, payments, orders, NullLogger<CheckoutService>.Instance);

    /// Pedido con los productos indicados y un retiro en el local con telefono y email validos (los datos de entrega son obligatorios).
    private static CreateOrderRequest Items(params (int Id, int Qty)[] lines) =>
        new(lines.Select(l => new OrderLineRequest(l.Id, l.Qty)).ToList(), "Retiro", null, OrderSamples.Phone, OrderSamples.Email);

    [Fact]
    public async Task Compra_aprobada_queda_Confirmada_con_precios_congelados()
    {
        var stock = new ScriptedStock(); var pay = new ScriptedPayments();
        var r = await Build(new InMemoryOrders(), stock, pay).PlaceAsync("user-1", "key-1", Items((1, 2), (2, 1)), CancellationToken.None);

        Assert.True(r.IsValid);
        Assert.Equal("Confirmado", r.Order!.Status);
        Assert.Null(r.Order.Reason);
        Assert.Equal(480000L * 2 + 520000L, r.Order.TotalCents);
        Assert.Equal(2, r.Order.Items.Count);
        Assert.Equal(1, stock.Reserves);
        Assert.Equal(1, pay.Charges);
        Assert.Equal(0, stock.Releases);
    }

    [Fact]
    public async Task Compra_aprobada_confirma_la_reserva_de_stock_despues_de_confirmar_el_pedido()
    {
        var stock = new ScriptedStock();
        await Build(new InMemoryOrders(), stock, new ScriptedPayments()).PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);
        Assert.Equal(1, stock.Confirms);
    }

    [Fact]
    public async Task Si_no_se_puede_confirmar_la_reserva_el_pedido_igual_queda_Confirmado()
    {
        var stock = new ScriptedStock { ThrowOnConfirm = true };
        var r = await Build(new InMemoryOrders(), stock, new ScriptedPayments()).PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        Assert.True(r.IsValid);
        Assert.Equal("Confirmado", r.Order!.Status);   // el stock ya esta descontado: la marca Confirmada se puede perder sin deshacer la compra
        Assert.Equal(0, stock.Releases);
    }

    [Theory]
    [InlineData(PaymentOutcome.Rejected)]
    [InlineData(PaymentOutcome.Unavailable)]
    public async Task Una_compra_rechazada_no_confirma_la_reserva(PaymentOutcome outcome)
    {
        var stock = new ScriptedStock();
        await Build(new InMemoryOrders(), stock, new ScriptedPayments(outcome)).PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);
        Assert.Equal(0, stock.Confirms);
        Assert.Equal(1, stock.Releases);
    }

    // ---- historial de estados (B3) ----
    [Fact]
    public async Task Compra_aprobada_deja_en_el_historial_el_alta_del_cliente_y_la_confirmacion_del_checkout()
    {
        var orders = new InMemoryOrders();
        await Build(orders, new ScriptedStock(), new ScriptedPayments())
            .PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None, buyerName: "Ana Gomez");

        var history = Assert.Single(orders.Saved).History;
        Assert.Equal(2, history.Count);
        Assert.Null(history[0].FromStatus);
        Assert.Equal(OrderStatus.Pendiente, history[0].ToStatus);
        Assert.Equal(OrderActorType.Cliente, history[0].ActorType);
        Assert.Equal("Ana Gomez", history[0].ActorName);
        Assert.Equal(OrderStatus.Pendiente, history[1].FromStatus);
        Assert.Equal(OrderStatus.Confirmado, history[1].ToStatus);
        Assert.Equal(OrderActorType.Sistema, history[1].ActorType);
        Assert.Equal("Checkout (API)", history[1].ActorName);
    }

    [Fact]
    public async Task Compra_sin_nombre_en_el_token_figura_como_Cliente_en_el_historial()
    {
        var orders = new InMemoryOrders();
        await Build(orders, new ScriptedStock(), new ScriptedPayments()).PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);
        Assert.Equal("Cliente", Assert.Single(orders.Saved).History[0].ActorName);
    }

    [Fact]
    public async Task Compra_rechazada_deja_el_motivo_en_el_historial()
    {
        var orders = new InMemoryOrders();
        await Build(orders, new ScriptedStock(StockReserveOutcome.InsufficientStock), new ScriptedPayments())
            .PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        var last = Assert.Single(orders.Saved).History.Last();
        Assert.Equal(OrderStatus.Rechazado, last.ToStatus);
        Assert.Equal(RejectionReason.SinStock, last.Reason);
    }

    [Fact]
    public async Task Un_reintento_con_la_misma_clave_no_duplica_el_historial()
    {
        var orders = new InMemoryOrders();
        var svc = Build(orders, new ScriptedStock(), new ScriptedPayments());
        await svc.PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);
        var before = Assert.Single(orders.Saved).History.Count;

        await svc.PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        Assert.Equal(before, Assert.Single(orders.Saved).History.Count);
    }

    [Fact]
    public async Task Sin_stock_rechaza_sin_cobrar_ni_liberar()
    {
        var stock = new ScriptedStock(StockReserveOutcome.InsufficientStock); var pay = new ScriptedPayments();
        var r = await Build(new InMemoryOrders(), stock, pay).PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        Assert.Equal("Rechazado", r.Order!.Status);
        Assert.Equal("SinStock", r.Order.Reason);
        Assert.Equal(0, pay.Charges);
        Assert.Equal(0, stock.Releases);
    }

    [Fact]
    public async Task Stock_caido_rechaza_con_StockNoDisponible_e_intenta_liberar()
    {
        var stock = new ScriptedStock(throwOnReserve: true); var pay = new ScriptedPayments();
        var r = await Build(new InMemoryOrders(), stock, pay).PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        Assert.Equal("Rechazado", r.Order!.Status);
        Assert.Equal("StockNoDisponible", r.Order.Reason);
        Assert.Equal(1, stock.Releases);
        Assert.Equal(0, pay.Charges);
    }

    [Fact]
    public async Task Stock_que_excede_el_timeout_rechaza_con_StockNoDisponible_y_no_falla_la_request()
    {
        var stock = new ScriptedStock(timeoutOnReserve: true); var pay = new ScriptedPayments();
        var r = await Build(new InMemoryOrders(), stock, pay).PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        Assert.Equal("Rechazado", r.Order!.Status);
        Assert.Equal("StockNoDisponible", r.Order.Reason);
        Assert.Equal(1, stock.Releases);
        Assert.Equal(0, pay.Charges);
    }

    [Fact]
    public async Task Pagos_que_excede_el_timeout_libera_el_stock_y_rechaza_con_PagoNoDisponible()
    {
        var stock = new ScriptedStock(); var pay = new ScriptedPayments(timeoutOnCharge: true);
        var r = await Build(new InMemoryOrders(), stock, pay).PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        Assert.Equal("Rechazado", r.Order!.Status);
        Assert.Equal("PagoNoDisponible", r.Order.Reason);
        Assert.Equal(1, stock.Releases);
    }

    [Fact]
    public async Task Pago_rechazado_libera_el_stock()
    {
        var stock = new ScriptedStock(); var pay = new ScriptedPayments(PaymentOutcome.Rejected);
        var r = await Build(new InMemoryOrders(), stock, pay).PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        Assert.Equal("Rechazado", r.Order!.Status);
        Assert.Equal("PagoFallido", r.Order.Reason);
        Assert.Equal(1, stock.Releases);
    }

    [Fact]
    public async Task Pagos_caido_libera_el_stock_y_rechaza_con_PagoNoDisponible()
    {
        var stock = new ScriptedStock(); var pay = new ScriptedPayments(throwOnCharge: true);
        var r = await Build(new InMemoryOrders(), stock, pay).PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        Assert.Equal("Rechazado", r.Order!.Status);
        Assert.Equal("PagoNoDisponible", r.Order.Reason);
        Assert.Equal(1, stock.Releases);
    }

    [Fact]
    public async Task Reintento_con_la_misma_clave_devuelve_el_mismo_pedido_sin_reservar_otra_vez()
    {
        var stock = new ScriptedStock(); var pay = new ScriptedPayments();
        var svc = Build(new InMemoryOrders(), stock, pay);

        var first = await svc.PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);
        var second = await svc.PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        Assert.False(first.Replayed);
        Assert.True(second.Replayed);
        Assert.Equal(first.Order!.Id, second.Order!.Id);
        Assert.Equal(1, stock.Reserves);
        Assert.Equal(1, pay.Charges);
    }

    [Fact]
    public async Task Reintento_con_la_misma_clave_y_los_mismos_productos_en_otro_orden_es_el_mismo_pedido()
    {
        var svc = Build(new InMemoryOrders(), new ScriptedStock(), new ScriptedPayments());

        var first = await svc.PlaceAsync("user-1", "key-1", Items((1, 2), (2, 1)), CancellationToken.None);
        var second = await svc.PlaceAsync("user-1", "key-1", Items((2, 1), (1, 1), (1, 1)), CancellationToken.None);   // mismas lineas, desordenadas y repetidas

        Assert.True(second.Replayed);
        Assert.Equal(first.Order!.Id, second.Order!.Id);
    }

    [Theory]
    [InlineData(1, 2)]   // misma clave, otra cantidad
    [InlineData(2, 1)]   // misma clave, otro producto
    public async Task Misma_clave_con_otro_carrito_no_devuelve_el_pedido_anterior_y_no_reserva_ni_cobra_de_nuevo(int productId, int quantity)
    {
        var stock = new ScriptedStock(); var pay = new ScriptedPayments();
        var orders = new InMemoryOrders();
        var svc = Build(orders, stock, pay);
        await svc.PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        var r = await svc.PlaceAsync("user-1", "key-1", Items((productId, quantity)), CancellationToken.None);

        Assert.True(r.KeyReused);
        Assert.False(r.IsValid);
        Assert.Null(r.Order);
        Assert.False(r.Replayed);
        Assert.Contains("clave", r.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Single(orders.Saved);
        Assert.Equal(1, stock.Reserves);
        Assert.Equal(1, pay.Charges);
    }

    [Fact]
    public async Task Misma_clave_con_otro_carrito_en_una_carrera_tambien_es_409()
    {
        // La otra request gana la carrera con otro carrito: en el primer intento no se ve, y al insertar ya existe.
        var other = new Order { UserId = "user-1", IdempotencyKey = "key-1" };
        other.Items.Add(new OrderItem { OrderId = other.Id, ProductId = 2, ProductName = "Otro", UnitPriceCents = 100, Quantity = 1 });
        var svc = Build(new LateWinnerOrders(other), new ScriptedStock(), new ScriptedPayments());

        var r = await svc.PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        Assert.True(r.KeyReused);
        Assert.Null(r.Order);
    }

    /// La clave aparece recien despues de intentar insertar (otra request la registro en el medio).
    private sealed class LateWinnerOrders(Order winner) : IOrderRepository
    {
        private bool _inserted;
        public Task<Order?> FindByKeyAsync(string userId, string key, CancellationToken ct) => Task.FromResult(_inserted ? winner : null);
        public Task<Order?> FindByIdAsync(string userId, Guid orderId, CancellationToken ct) => Task.FromResult<Order?>(null);
        public Task<bool> TryAddAsync(Order order, CancellationToken ct) { _inserted = true; return Task.FromResult(false); }
        public Task SaveAsync(CancellationToken ct) => Task.CompletedTask;
    }

    // ---- datos de entrega y contacto (B4) ----
    private static CreateOrderRequest WithDelivery(string? method, string? address, string? phone, string? email, params (int Id, int Qty)[] lines) =>
        new(lines.Select(l => new OrderLineRequest(l.Id, l.Qty)).ToList(), method, address, phone, email);

    [Fact]
    public async Task El_envio_guarda_la_direccion_el_telefono_y_el_email_con_el_pedido()
    {
        var orders = new InMemoryOrders();
        var r = await Build(orders, new ScriptedStock(), new ScriptedPayments()).PlaceAsync("user-1", "key-1",
            WithDelivery(" Envio ", "  Av. Siempre Viva 742  ", " 11 5555-1234 ", " cliente@mercadoya.local ", (1, 1)), CancellationToken.None);

        Assert.True(r.IsValid);
        Assert.Equal("Envio", r.Order!.DeliveryMethod);
        Assert.Equal("Av. Siempre Viva 742", r.Order.DeliveryAddress);   // sin espacios sobrantes
        Assert.Equal("11 5555-1234", r.Order.ContactPhone);
        Assert.Equal("cliente@mercadoya.local", r.Order.ContactEmail);
        var saved = orders.Saved.Single();
        Assert.Equal(DeliveryMethod.Envio, saved.DeliveryMethod);
        Assert.Equal("Av. Siempre Viva 742", saved.DeliveryAddress);
    }

    [Fact]
    public async Task El_retiro_no_lleva_direccion_aunque_se_envie_una()
    {
        var r = await Build(new InMemoryOrders(), new ScriptedStock(), new ScriptedPayments()).PlaceAsync("user-1", "key-1",
            WithDelivery("Retiro", "Una direccion que no corresponde", OrderSamples.Phone, OrderSamples.Email, (1, 1)), CancellationToken.None);

        Assert.True(r.IsValid);
        Assert.Equal("Retiro", r.Order!.DeliveryMethod);
        Assert.Null(r.Order.DeliveryAddress);
    }

    [Theory]
    [InlineData(null, null, "11 5555-1234", "a@b.co", "forma de entrega")]
    [InlineData("Correo", null, "11 5555-1234", "a@b.co", "forma de entrega")]
    [InlineData("Envio", null, "11 5555-1234", "a@b.co", "dirección")]
    [InlineData("Retiro", null, null, "a@b.co", "teléfono")]
    [InlineData("Retiro", null, "123", "a@b.co", "teléfono")]
    [InlineData("Retiro", null, "11 5555-1234", null, "email")]
    [InlineData("Retiro", null, "11 5555-1234", "sin-arroba", "email")]
    public async Task Sin_datos_de_entrega_validos_se_rechaza_sin_reservar_ni_cobrar_ni_guardar(string? method, string? address, string? phone, string? email, string expected)
    {
        var stock = new ScriptedStock(); var pay = new ScriptedPayments(); var orders = new InMemoryOrders();

        var r = await Build(orders, stock, pay).PlaceAsync("user-1", "key-1", WithDelivery(method, address, phone, email, (1, 1)), CancellationToken.None);

        Assert.False(r.IsValid);
        Assert.Contains(expected, r.Error);
        Assert.False(r.KeyReused);
        Assert.Empty(orders.Saved);
        Assert.Equal(0, stock.Reserves);
        Assert.Equal(0, pay.Charges);
    }

    [Fact]
    public async Task Un_pedido_sin_ningun_dato_de_entrega_se_rechaza()
    {
        // Un cliente que no conoce los campos nuevos (cuerpo solo con items): 400 y no se crea nada.
        var orders = new InMemoryOrders();
        var r = await Build(orders, new ScriptedStock(), new ScriptedPayments()).PlaceAsync("user-1", "key-1",
            new CreateOrderRequest([new OrderLineRequest(1, 1)]), CancellationToken.None);
        Assert.False(r.IsValid);
        Assert.Empty(orders.Saved);
    }

    [Fact]
    public async Task Reintento_con_los_mismos_datos_y_el_email_en_otras_mayusculas_es_el_mismo_pedido()
    {
        var svc = Build(new InMemoryOrders(), new ScriptedStock(), new ScriptedPayments());
        var first = await svc.PlaceAsync("user-1", "key-1", WithDelivery("Envio", "Calle 12345", OrderSamples.Phone, "Cliente@MercadoYa.local", (1, 1)), CancellationToken.None);
        var again = await svc.PlaceAsync("user-1", "key-1", WithDelivery("Envio", "Calle 12345", OrderSamples.Phone, "cliente@mercadoya.local", (1, 1)), CancellationToken.None);

        Assert.True(again.Replayed);
        Assert.Equal(first.Order!.Id, again.Order!.Id);
    }

    [Theory]
    [InlineData("Retiro", null, "11 5555-1234", "cliente@mercadoya.local")]   // otra forma de entrega
    [InlineData("Envio", "Otra calle 999", "11 5555-1234", "cliente@mercadoya.local")]   // otra direccion
    [InlineData("Envio", "Calle 12345", "11 4444-0000", "cliente@mercadoya.local")]   // otro telefono
    [InlineData("Envio", "Calle 12345", "11 5555-1234", "otro@mercadoya.local")]   // otro email
    public async Task Misma_clave_y_mismos_productos_pero_otros_datos_de_entrega_es_409(string method, string? address, string phone, string email)
    {
        var stock = new ScriptedStock(); var orders = new InMemoryOrders();
        var svc = Build(orders, stock, new ScriptedPayments());
        await svc.PlaceAsync("user-1", "key-1", WithDelivery("Envio", "Calle 12345", "11 5555-1234", "cliente@mercadoya.local", (1, 1)), CancellationToken.None);

        var r = await svc.PlaceAsync("user-1", "key-1", WithDelivery(method, address, phone, email, (1, 1)), CancellationToken.None);

        Assert.True(r.KeyReused);
        Assert.Null(r.Order);
        Assert.Single(orders.Saved);
        Assert.Equal(1, stock.Reserves);
    }

    [Fact]
    public async Task La_misma_clave_en_otro_usuario_crea_otro_pedido()
    {
        var svc = Build(new InMemoryOrders(), new ScriptedStock(), new ScriptedPayments());

        var a = await svc.PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);
        var b = await svc.PlaceAsync("user-2", "key-1", Items((1, 1)), CancellationToken.None);

        Assert.False(b.Replayed);
        Assert.False(a.Order!.Id == b.Order!.Id);
    }

    [Fact]
    public async Task Producto_inexistente_o_dado_de_baja_es_invalido()
    {
        var svc = Build(new InMemoryOrders(), new ScriptedStock(), new ScriptedPayments());

        var missing = await svc.PlaceAsync("user-1", "k1", Items((999, 1)), CancellationToken.None);
        var inactive = await svc.PlaceAsync("user-1", "k2", Items((3, 1)), CancellationToken.None);

        Assert.False(missing.IsValid);
        Assert.False(inactive.IsValid);
        Assert.Contains("999", missing.Error);                        // ya no existe: solo se conoce el numero
        Assert.Contains("Producto dado de baja", inactive.Error);     // dado de baja: el aviso dice cual es por su nombre
    }

    [Fact]
    public async Task Sin_Idempotency_Key_es_invalido()
    {
        var svc = Build(new InMemoryOrders(), new ScriptedStock(), new ScriptedPayments());

        Assert.False((await svc.PlaceAsync("user-1", null, Items((1, 1)), CancellationToken.None)).IsValid);
        Assert.False((await svc.PlaceAsync("user-1", "   ", Items((1, 1)), CancellationToken.None)).IsValid);
        Assert.False((await svc.PlaceAsync("user-1", new string('x', 101), Items((1, 1)), CancellationToken.None)).IsValid);
    }

    [Fact]
    public void Normalize_suma_los_productos_repetidos()
    {
        var lines = CheckoutService.Normalize(Items((2, 1), (1, 2), (2, 3)).Items, out var error);

        Assert.Null(error);
        Assert.Equal(2, lines!.Count);
        Assert.Equal(1, lines[0].ProductId);
        Assert.Equal(2, lines[0].Quantity);
        Assert.Equal(2, lines[1].ProductId);
        Assert.Equal(4, lines[1].Quantity);
    }

    [Fact]
    public void Normalize_rechaza_pedido_vacio_cantidades_invalidas_y_excesos()
    {
        Assert.Null(CheckoutService.Normalize(null, out _));
        Assert.Null(CheckoutService.Normalize(Items().Items, out _));
        Assert.Null(CheckoutService.Normalize(Items((1, 0)).Items, out _));
        Assert.Null(CheckoutService.Normalize(Items((1, -2)).Items, out _));
        Assert.Null(CheckoutService.Normalize(Items((0, 1)).Items, out _));
        Assert.Null(CheckoutService.Normalize(Items((1, 60), (1, 60)).Items, out _));   // 120 > 99 una vez unificado
    }

    [Fact]
    public void Normalize_rechaza_una_linea_nula_sin_lanzar_excepcion()
    {
        var lines = new List<OrderLineRequest> { null! };   // el JSON "items": [null]

        Assert.Null(CheckoutService.Normalize(lines, out var error));
        Assert.Equal("Hay una linea vacia en el pedido.", error);
        Assert.Null(CheckoutService.Normalize(new List<OrderLineRequest> { new(1, 1), null! }, out _));
    }

    [Fact]
    public void Normalize_rechaza_cantidades_que_desbordan_un_int_al_sumarse()
    {
        // 2147483647 + 2147483647 desborda un int: antes lanzaba OverflowException (500); ahora supera el maximo por producto y da 400.
        Assert.Null(CheckoutService.Normalize(Items((1, int.MaxValue), (1, int.MaxValue)).Items, out var error));
        Assert.Contains("99", error);
        Assert.Null(CheckoutService.Normalize(Items((1, int.MaxValue)).Items, out _));
    }

    [Fact]
    public async Task El_pago_fake_rechaza_importes_que_terminan_en_999_centavos()
    {
        var gw = new FakePaymentGateway();

        Assert.Equal(PaymentOutcome.Rejected, (await gw.ChargeAsync(Guid.NewGuid(), 999, CancellationToken.None)).Outcome);
        Assert.Equal(PaymentOutcome.Approved, (await gw.ChargeAsync(Guid.NewGuid(), 480000, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Guarda_el_nombre_del_comprador_en_el_pedido()
    {
        var orders = new InMemoryOrders();
        var r = await Build(orders, new ScriptedStock(), new ScriptedPayments())
            .PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None, "  Cliente Prueba ");

        Assert.Equal("Cliente Prueba", r.Order!.BuyerName);
        Assert.Equal("Cliente Prueba", orders.Saved.Single().BuyerName);
    }

    [Fact]
    public async Task Sin_nombre_el_pedido_se_crea_igual()
    {
        var r = await Build(new InMemoryOrders(), new ScriptedStock(), new ScriptedPayments())
            .PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        Assert.True(r.IsValid);
        Assert.Equal("", r.Order!.BuyerName);
    }

    [Fact]
    public async Task Consultar_un_pedido_propio_lo_devuelve()
    {
        var checkout = Build(new InMemoryOrders(), new ScriptedStock(), new ScriptedPayments());
        var placed = await checkout.PlaceAsync("user-1", "key-1", Items((1, 2)), CancellationToken.None);

        var found = await checkout.GetAsync("user-1", placed.Order!.Id, CancellationToken.None);

        Assert.NotNull(found);
        Assert.Equal(placed.Order.Id, found!.Id);
        Assert.Equal("Confirmado", found.Status);
        Assert.Single(found.Items);
    }

    [Fact]
    public async Task Consultar_el_pedido_de_otro_usuario_o_inexistente_devuelve_null()
    {
        var checkout = Build(new InMemoryOrders(), new ScriptedStock(), new ScriptedPayments());
        var placed = await checkout.PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        Assert.Null(await checkout.GetAsync("user-2", placed.Order!.Id, CancellationToken.None));
        Assert.Null(await checkout.GetAsync("user-1", Guid.NewGuid(), CancellationToken.None));
    }

    // ---- total esperado (precios que vio el cliente) ----
    private static CreateOrderRequest WithExpected(CreateOrderRequest r, long? expected) => r with { ExpectedTotalCents = expected };

    [Fact]
    public async Task Si_el_total_que_vio_el_cliente_ya_no_coincide_no_se_crea_ni_cobra_nada()
    {
        var orders = new InMemoryOrders(); var stock = new ScriptedStock(); var pay = new ScriptedPayments();
        // El cliente vio 4.000,00 (un precio viejo); hoy la yerba cuesta 4.800,00.
        var r = await Build(orders, stock, pay).PlaceAsync("user-1", "key-1", WithExpected(Items((1, 1)), 400000), CancellationToken.None);

        Assert.True(r.PriceChanged);
        Assert.Equal(480000L, r.CurrentTotalCents);
        Assert.Null(r.Order);
        Assert.Empty(orders.Saved);
        Assert.Equal(0, stock.Reserves);
        Assert.Equal(0, pay.Charges);
    }

    [Fact]
    public async Task Si_el_total_que_vio_el_cliente_coincide_la_compra_sigue_normal()
    {
        var r = await Build(new InMemoryOrders(), new ScriptedStock(), new ScriptedPayments())
            .PlaceAsync("user-1", "key-1", WithExpected(Items((1, 2), (2, 1)), 480000L * 2 + 520000L), CancellationToken.None);

        Assert.False(r.PriceChanged);
        Assert.Equal("Confirmado", r.Order!.Status);
    }

    [Fact]
    public async Task Sin_total_esperado_se_cobra_el_precio_actual_como_siempre()
    {
        var r = await Build(new InMemoryOrders(), new ScriptedStock(), new ScriptedPayments()).PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);
        Assert.False(r.PriceChanged);
        Assert.Equal(480000L, r.Order!.TotalCents);
    }

    [Fact]
    public async Task Un_reintento_de_un_pedido_ya_creado_devuelve_ese_pedido_aunque_el_total_esperado_ya_no_coincida()
    {
        // El doble clic / reintento de red: el pedido ya existe, el precio pudo cambiar despues. No debe dar 409 ni duplicar.
        var orders = new InMemoryOrders();
        var svc = Build(orders, new ScriptedStock(), new ScriptedPayments());
        await svc.PlaceAsync("user-1", "key-1", WithExpected(Items((1, 1)), 480000), CancellationToken.None);

        var retry = await svc.PlaceAsync("user-1", "key-1", WithExpected(Items((1, 1)), 400000), CancellationToken.None);

        Assert.False(retry.PriceChanged);
        Assert.True(retry.Replayed);
        Assert.Single(orders.Saved);
    }

    // ---- modo Sync: Pagos sin respuesta y cliente que se desconecta ----
    private sealed class CountingRefunds(RefundOutcome outcome = RefundOutcome.Refunded, bool throws = false) : IPaymentRefunds
    {
        public int Calls { get; private set; }
        public Task<RefundOutcome> RefundAsync(Guid orderId, long amountCents, CancellationToken ct)
        {
            Calls++;
            if (throws) throw new HttpRequestException("pagos caido");
            return Task.FromResult(outcome);
        }
    }

    private static CheckoutService BuildWithRefunds(IOrderRepository orders, ScriptedStock stock, IPaymentGateway payments, IPaymentRefunds refunds) =>
        new(new StubProducts(Yerba, Cafe, Baja), stock, payments, orders, NullLogger<CheckoutService>.Instance, refunds: refunds);

    [Fact]
    public async Task Si_Pagos_no_responde_se_libera_el_stock_y_se_pide_la_devolucion_por_si_el_cobro_se_aplico()
    {
        var stock = new ScriptedStock(); var refunds = new CountingRefunds();
        var r = await BuildWithRefunds(new InMemoryOrders(), stock, new ScriptedPayments(PaymentOutcome.Unavailable), refunds)
            .PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        Assert.Equal("Rechazado", r.Order!.Status);
        Assert.Equal("PagoNoDisponible", r.Order.Reason);
        Assert.Equal(1, stock.Releases);
        Assert.Equal(1, refunds.Calls);
    }

    [Fact]
    public async Task Si_Pagos_no_responde_y_la_devolucion_tambien_falla_el_pedido_igual_queda_Rechazado()
    {
        var r = await BuildWithRefunds(new InMemoryOrders(), new ScriptedStock(), new ScriptedPayments(PaymentOutcome.Unavailable), new CountingRefunds(throws: true))
            .PlaceAsync("user-1", "key-1", Items((1, 1)), CancellationToken.None);

        Assert.Equal("Rechazado", r.Order!.Status);
        Assert.Equal("PagoNoDisponible", r.Order.Reason);
    }

    [Fact]
    public async Task Un_pago_rechazado_o_aprobado_no_pide_devolucion()
    {
        var refunds = new CountingRefunds();
        await BuildWithRefunds(new InMemoryOrders(), new ScriptedStock(), new ScriptedPayments(PaymentOutcome.Rejected), refunds).PlaceAsync("user-1", "k1", Items((1, 1)), CancellationToken.None);
        await BuildWithRefunds(new InMemoryOrders(), new ScriptedStock(), new ScriptedPayments(PaymentOutcome.Approved), refunds).PlaceAsync("user-1", "k2", Items((1, 1)), CancellationToken.None);
        Assert.Equal(0, refunds.Calls);
    }

    private sealed class CancelOnChargePayments(CancellationTokenSource cts) : IPaymentGateway
    {
        public Task<PaymentResult> ChargeAsync(Guid orderId, long amountCents, CancellationToken ct)
        {
            cts.Cancel();   // el cliente corta la conexion mientras se cobra
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new PaymentResult(PaymentOutcome.Approved));
        }
    }

    [Fact]
    public async Task Si_el_cliente_se_desconecta_una_vez_creado_el_pedido_el_pedido_igual_llega_a_su_estado_final()
    {
        var orders = new InMemoryOrders(); var stock = new ScriptedStock();
        using var cts = new CancellationTokenSource();
        var r = await Build2(orders, stock, new CancelOnChargePayments(cts)).PlaceAsync("user-1", "key-1", Items((1, 1)), cts.Token);

        Assert.Equal("Confirmado", r.Order!.Status);   // no queda Pendiente ni cobrado sin confirmar
        Assert.Equal(OrderStatus.Confirmado, Assert.Single(orders.Saved).Status);
        Assert.Equal(1, stock.Confirms);
    }

    private static CheckoutService Build2(IOrderRepository orders, ScriptedStock stock, IPaymentGateway payments) =>
        new(new StubProducts(Yerba, Cafe, Baja), stock, payments, orders, NullLogger<CheckoutService>.Instance);
}
