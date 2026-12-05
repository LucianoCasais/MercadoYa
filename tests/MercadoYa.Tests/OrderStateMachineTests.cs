using MercadoYa.Modules.Pedidos;
using MercadoYa.Shared;
using Xunit;

namespace MercadoYa.Tests;

public class OrderStateMachineTests
{
    [Fact] public void Pendiente_a_Confirmado_es_valido() => Assert.True(new Order().TryTransition(OrderStatus.Confirmado));

    [Fact] public void Rechazado_exige_motivo()
    {
        var o = new Order();
        Assert.False(o.TryTransition(OrderStatus.Rechazado));
        Assert.True(o.TryTransition(OrderStatus.Rechazado, RejectionReason.SinStock));
    }

    [Fact] public void Confirmado_solo_avanza_a_Entregado_o_Cancelado()
    {
        var o = new Order(); o.TryTransition(OrderStatus.Confirmado);
        Assert.False(o.TryTransition(OrderStatus.Pendiente));
        Assert.True(o.TryTransition(OrderStatus.Cancelado));
    }

    [Fact] public void Estados_finales_no_cambian()
    {
        var o = new Order(); o.TryTransition(OrderStatus.Rechazado, RejectionReason.PagoFallido);
        Assert.False(o.TryTransition(OrderStatus.Confirmado));
    }

    // ---- historial de estados ----
    [Fact] public void El_alta_queda_en_el_historial_sin_estado_anterior()
    {
        var o = new Order { BuyerName = "Ana Gomez" };
        o.RecordCreation(OrderActor.Cliente(o.BuyerName));
        var h = Assert.Single(o.History);
        Assert.Null(h.FromStatus);
        Assert.Equal(OrderStatus.Pendiente, h.ToStatus);
        Assert.Null(h.Reason);
        Assert.Equal(OrderActorType.Cliente, h.ActorType);
        Assert.Equal("Ana Gomez", h.ActorName);
        Assert.Equal(o.Id, h.OrderId);
        Assert.Equal(o.CreatedAt, h.CreatedAt);
    }

    [Fact] public void Cada_cambio_valido_agrega_una_fila_con_estado_anterior_motivo_y_actor()
    {
        var o = new Order();
        Assert.True(o.TryTransition(OrderStatus.Confirmado, actor: OrderActor.Saga));
        Assert.True(o.TryTransition(OrderStatus.Cancelado, actor: OrderActor.Admin("Diego")));

        Assert.Equal(2, o.History.Count);
        Assert.Equal((OrderStatus.Pendiente, OrderStatus.Confirmado, OrderActorType.Sistema, "SAGA (worker)"),
            (o.History[0].FromStatus!.Value, o.History[0].ToStatus, o.History[0].ActorType, o.History[0].ActorName));
        Assert.Equal((OrderStatus.Confirmado, OrderStatus.Cancelado, OrderActorType.Admin, "Diego"),
            (o.History[1].FromStatus!.Value, o.History[1].ToStatus, o.History[1].ActorType, o.History[1].ActorName));
    }

    [Fact] public void El_rechazo_guarda_su_motivo_en_el_historial()
    {
        var o = new Order();
        Assert.True(o.TryTransition(OrderStatus.Rechazado, RejectionReason.PagoFallido, OrderActor.Checkout));
        var h = Assert.Single(o.History);
        Assert.Equal(RejectionReason.PagoFallido, h.Reason);
        Assert.Equal("Checkout (API)", h.ActorName);
    }

    [Fact] public void Un_cambio_invalido_no_agrega_nada_al_historial()
    {
        var o = new Order();
        Assert.False(o.TryTransition(OrderStatus.Entregado));                      // Pendiente -> Entregado no existe
        Assert.False(o.TryTransition(OrderStatus.Rechazado));                      // falta el motivo
        Assert.False(o.TryTransition(OrderStatus.Confirmado, RejectionReason.SinStock));   // motivo sin rechazo
        Assert.Empty(o.History);
    }

    [Fact] public void Sin_actor_el_cambio_figura_como_Sistema()
    {
        var o = new Order();
        o.TryTransition(OrderStatus.Confirmado);
        Assert.Equal((OrderActorType.Sistema, "Sistema"), (o.History[0].ActorType, o.History[0].ActorName));
    }

    [Theory]
    [InlineData(null, "Admin")]
    [InlineData("", "Admin")]
    [InlineData("   ", "Admin")]
    [InlineData("  Luciano  ", "Luciano")]
    public void El_nombre_del_actor_se_limpia_y_tiene_un_valor_por_defecto(string? name, string expected) =>
        Assert.Equal(expected, OrderActor.Admin(name).Name);

    [Fact] public void El_nombre_del_actor_se_recorta_al_maximo_de_la_columna() =>
        Assert.Equal(OrderActor.MaxNameLength, OrderActor.Cliente(new string('x', 500)).Name.Length);

    [Fact] public void Las_personas_llevan_su_id_y_el_sistema_no()
    {
        Assert.Equal("sub-1", OrderActor.Admin("Diego", "  sub-1 ").Id);
        Assert.Equal("desconocido", OrderActor.Admin("Diego").Id);        // sin id en el token: la tabla igual lo exige
        Assert.Equal("desconocido", OrderActor.Cliente("Ana", "  ").Id);
        Assert.Equal(OrderActor.MaxIdLength, OrderActor.Cliente("Ana", new string('x', 300)).Id!.Length);
        Assert.Null(OrderActor.Saga.Id);
        Assert.Null(OrderActor.Checkout.Id);
        Assert.Null(OrderActor.Sistema.Id);
    }

    [Fact] public void El_cambio_guarda_el_id_del_actor_y_la_nota_sin_espacios_sobrantes()
    {
        var o = new Order(); o.TryTransition(OrderStatus.Confirmado);
        Assert.True(o.TryTransition(OrderStatus.Cancelado, actor: OrderActor.Admin("Diego", "sub-diego"), note: "  Cliente arrepentido  "));
        var h = o.History[1];
        Assert.Equal("sub-diego", h.ActorId);
        Assert.Equal("Cliente arrepentido", h.Note);
        Assert.Null(o.History[0].ActorId);
        Assert.Null(o.History[0].Note);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(" motivo ", "motivo")]
    public void La_nota_se_limpia_y_si_queda_vacia_es_null(string? note, string? expected) =>
        Assert.Equal(expected, OrderActor.CleanNote(note));

    [Fact] public void La_nota_se_recorta_al_maximo_de_la_columna() =>
        Assert.Equal(OrderActor.MaxNoteLength, OrderActor.CleanNote(new string('x', 500))!.Length);
}
