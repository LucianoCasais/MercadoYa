using MercadoYa.Modules.Pedidos;

namespace MercadoYa.Tests;

/// Datos de entrega y contacto validos para los pedidos de prueba: la tabla pedidos."Order" los exige (NOT NULL y CHECK).
internal static class OrderSamples
{
    public const string Phone = "11 5555-1234";
    public const string Email = "cliente@mercadoya.local";
    public const string Address = "Av. Siempre Viva 742, Springfield";

    public static DeliveryInfo Pickup => new(DeliveryMethod.Retiro, null, Phone, Email);
    public static DeliveryInfo Shipping => new(DeliveryMethod.Envio, Address, Phone, Email);

    /// Le pone al pedido un retiro en el local con telefono y email validos.
    public static Order WithContact(this Order order)
    {
        order.SetDelivery(Pickup);
        return order;
    }
}
