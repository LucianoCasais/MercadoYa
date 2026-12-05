using MercadoYa.Modules.Pedidos;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MercadoYa.Tests;

/// El worker llama a AddPedidosModule pero no tiene catalogo. En Development, .NET valida al construir que todo servicio registrado
/// tenga sus dependencias: si el modulo registra algo que necesita el catalogo (como CheckoutService con IProductLookup), el worker
/// no arranca. Esta prueba arma el contenedor con SOLO el modulo, con la misma validacion, para que ese error se vea al correr los tests.
public class PedidosModuleWiringTests
{
    private static ServiceProvider Build() => new ServiceCollection()
        .AddLogging()
        .AddPedidosModule("Host=localhost;Database=wiring")
        .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

    [Fact]
    public void El_modulo_de_pedidos_se_puede_construir_sin_catalogo_como_en_el_worker()
    {
        using var sp = Build();   // ValidateOnBuild lanza si falta alguna dependencia

        using var scope = sp.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<OrderSagaProcessor>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ISagaOrderStore>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<AdminOrderService>());
    }

    [Fact]
    public void CheckoutService_lo_registra_la_API_no_el_modulo()
    {
        using var sp = Build();
        using var scope = sp.CreateScope();

        Assert.Null(scope.ServiceProvider.GetService<CheckoutService>());
    }
}
