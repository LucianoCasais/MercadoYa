extern alias payments;

using System.Diagnostics;
using payments::MercadoYa.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MercadoYa.Tests;

public class PaymentRulesTests
{
    [Theory]
    [InlineData(999, true)]       // $ 9,99
    [InlineData(1999, true)]
    [InlineData(480000, false)]   // $ 4.800,00
    [InlineData(998, false)]
    [InlineData(9990, false)]
    public void Solo_se_rechazan_los_importes_cuyos_centavos_terminan_en_999(long cents, bool rejected) =>
        Assert.Equal(rejected, PaymentRules.IsRejected(cents));
}

/// PaymentProcessor contra la BD payments real: la idempotencia depende del indice unico de OrderId.
[Collection("payments-db")]
[Trait("Category", "Integracion")]
public sealed class PaymentProcessorTests(PaymentsDbFixture pg)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private async Task<ChargeResult> ChargeAsync(Guid orderId, long cents)
    {
        await using var db = pg.NewContext();
        return await new PaymentProcessor(db, NullLogger<PaymentProcessor>.Instance).ChargeAsync(orderId, cents, Ct);
    }

    [Fact]
    public async Task Cobro_normal_se_aprueba_y_queda_registrado()
    {
        var order = Guid.NewGuid();

        var r = await ChargeAsync(order, 480000);

        Assert.Equal((true, null, false), (r.Approved, r.Reason, r.Replayed));
        var rec = Assert.Single(await pg.RecordsOfAsync(order));
        Assert.Equal((PaymentStatuses.Aprobado, 480000L, (string?)null), (rec.Status, rec.AmountCents, rec.Reason));
    }

    [Fact]
    public async Task Importe_terminado_en_999_se_rechaza_con_motivo()
    {
        var order = Guid.NewGuid();

        var r = await ChargeAsync(order, 999);

        Assert.False(r.Approved);
        Assert.Equal(PaymentRules.RejectedReason, r.Reason);
        Assert.Equal(PaymentStatuses.Rechazado, Assert.Single(await pg.RecordsOfAsync(order)).Status);
    }

    [Fact]
    public async Task Repetir_el_cobro_devuelve_el_mismo_resultado_sin_cobrar_otra_vez()
    {
        var order = Guid.NewGuid();

        var first = await ChargeAsync(order, 250000);
        var second = await ChargeAsync(order, 250000);   // reintento del worker / mensaje duplicado

        Assert.False(first.Replayed);
        Assert.True(second.Replayed);
        Assert.Equal(first.Approved, second.Approved);
        Assert.Single(await pg.RecordsOfAsync(order));
    }

    [Fact]
    public async Task Repetir_un_cobro_rechazado_sigue_rechazado()
    {
        var order = Guid.NewGuid();
        await ChargeAsync(order, 1999);

        var again = await ChargeAsync(order, 1999);

        Assert.Equal((false, true), (again.Approved, again.Replayed));
        Assert.Equal(PaymentRules.RejectedReason, again.Reason);
    }

    [Fact]
    public async Task Mismo_pedido_con_otro_importe_es_un_conflicto_y_no_cambia_el_cobro()
    {
        var order = Guid.NewGuid();
        await ChargeAsync(order, 480000);

        var ex = await Assert.ThrowsAsync<PaymentConflictException>(() => ChargeAsync(order, 1000));

        Assert.Equal(order, ex.OrderId);
        Assert.Equal(480000, Assert.Single(await pg.RecordsOfAsync(order)).AmountCents);
    }

    [Fact]
    public async Task Veinte_cobros_simultaneos_del_mismo_pedido_registran_uno_solo()
    {
        var order = Guid.NewGuid();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Cada llamada con su propio DbContext (como requests distintas); todas esperan la largada y salen a la vez.
        var calls = Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            return await ChargeAsync(order, 330000);
        })).ToList();
        start.SetResult();
        var results = await Task.WhenAll(calls);

        Assert.All(results, r => Assert.True(r.Approved));
        Assert.Single(results, r => !r.Replayed);   // exactamente uno cobro de verdad; el resto recibio el resultado guardado
        Assert.Single(await pg.RecordsOfAsync(order));
    }

    [Fact]
    public async Task Pedido_vacio_o_importe_no_positivo_se_rechazan_sin_registrar()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => ChargeAsync(Guid.Empty, 100));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ChargeAsync(Guid.NewGuid(), 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ChargeAsync(Guid.NewGuid(), -5));
        Assert.Empty(await pg.RecordsOfAsync(Guid.Empty));
    }

    // ---- devolucion ----

    private async Task<RefundResult> RefundAsync(Guid orderId, long cents)
    {
        await using var db = pg.NewContext();
        return await new PaymentProcessor(db, NullLogger<PaymentProcessor>.Instance).RefundAsync(orderId, cents, Ct);
    }

    [Fact]
    public async Task Devolver_un_cobro_aprobado_lo_deja_Reembolsado_con_la_fecha()
    {
        var order = Guid.NewGuid();
        await ChargeAsync(order, 480000);

        var r = await RefundAsync(order, 480000);

        Assert.Equal((true, false), (r.Refunded, r.Replayed));
        var rec = Assert.Single(await pg.RecordsOfAsync(order));
        Assert.Equal((PaymentStatuses.Reembolsado, 480000L), (rec.Status, rec.AmountCents));
        Assert.NotNull(rec.RefundedAt);
    }

    [Fact]
    public async Task Repetir_la_devolucion_no_devuelve_dos_veces()
    {
        var order = Guid.NewGuid();
        await ChargeAsync(order, 250000);
        await RefundAsync(order, 250000);
        var refundedAt = Assert.Single(await pg.RecordsOfAsync(order)).RefundedAt;

        var again = await RefundAsync(order, 250000);   // reintento de quien cancela

        Assert.Equal((true, true), (again.Refunded, again.Replayed));
        var rec = Assert.Single(await pg.RecordsOfAsync(order));
        Assert.Equal((PaymentStatuses.Reembolsado, refundedAt), (rec.Status, rec.RefundedAt));
    }

    [Fact]
    public async Task Devolver_un_cobro_rechazado_no_devuelve_nada_y_no_lo_cambia()
    {
        var order = Guid.NewGuid();
        await ChargeAsync(order, 1999);

        var r = await RefundAsync(order, 1999);

        Assert.Equal((false, true), (r.Refunded, r.Replayed));
        var rec = Assert.Single(await pg.RecordsOfAsync(order));
        Assert.Equal((PaymentStatuses.Rechazado, (DateTimeOffset?)null), (rec.Status, rec.RefundedAt));
    }

    [Fact]
    public async Task Devolver_sin_cobro_anula_el_pedido_y_el_cobro_posterior_se_rechaza()
    {
        var order = Guid.NewGuid();

        var refund = await RefundAsync(order, 330000);    // por ejemplo, un pedido vencido antes de que el worker cobrara
        var late = await ChargeAsync(order, 330000);      // el worker atrasado intenta cobrar despues

        Assert.Equal((false, false), (refund.Refunded, refund.Replayed));
        Assert.Equal((false, PaymentRules.VoidedReason, true), (late.Approved, late.Reason, late.Replayed));
        Assert.Equal(PaymentStatuses.Anulado, Assert.Single(await pg.RecordsOfAsync(order)).Status);
    }

    [Fact]
    public async Task Cobrar_otra_vez_un_pedido_reembolsado_no_vuelve_a_cobrar()
    {
        var order = Guid.NewGuid();
        await ChargeAsync(order, 480000);
        await RefundAsync(order, 480000);

        var again = await ChargeAsync(order, 480000);   // mensaje duplicado que llega despues de la cancelacion

        Assert.Equal((false, PaymentRules.RefundedReason, true), (again.Approved, again.Reason, again.Replayed));
        Assert.Equal(PaymentStatuses.Reembolsado, Assert.Single(await pg.RecordsOfAsync(order)).Status);
    }

    [Fact]
    public async Task Devolver_otro_importe_es_un_conflicto_y_no_cambia_el_cobro()
    {
        var order = Guid.NewGuid();
        await ChargeAsync(order, 480000);

        var ex = await Assert.ThrowsAsync<PaymentConflictException>(() => RefundAsync(order, 1000));

        Assert.Equal(order, ex.OrderId);
        Assert.Contains("no se puede devolver", ex.Message);
        Assert.Equal(PaymentStatuses.Aprobado, Assert.Single(await pg.RecordsOfAsync(order)).Status);
    }

    [Fact]
    public async Task Veinte_devoluciones_simultaneas_devuelven_una_sola_vez()
    {
        var order = Guid.NewGuid();
        await ChargeAsync(order, 330000);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var calls = Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            return await RefundAsync(order, 330000);
        })).ToList();
        start.SetResult();
        var results = await Task.WhenAll(calls);

        Assert.All(results, r => Assert.True(r.Refunded));
        Assert.Single(results, r => !r.Replayed);   // una sola devolvio de verdad; el resto vio el pedido ya reembolsado
        Assert.Equal(PaymentStatuses.Reembolsado, Assert.Single(await pg.RecordsOfAsync(order)).Status);
    }

    [Fact]
    public async Task Cobro_y_devolucion_simultaneos_nunca_dejan_la_plata_cobrada()
    {
        // Un pedido que vence (devolucion) mientras un worker todavia lo cobra: gane quien gane, el pedido no queda cobrado.
        // El cobro sale con un retraso distinto en cada vuelta (de 0 a ~4 ms): asi se prueban los dos ordenes y los choques
        // en el INSERT, y no solo el caso en que el cobro llega primero.
        for (var i = 0; i < 40; i++)
        {
            var order = Guid.NewGuid();
            var delay = TimeSpan.FromMilliseconds(i * 0.1);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var charge = Task.Run(async () => { await start.Task; SpinFor(delay); return await ChargeAsync(order, 480000); });
            var refund = Task.Run(async () => { await start.Task; return await RefundAsync(order, 480000); });
            start.SetResult();
            var (c, r) = (await charge, await refund);

            var rec = Assert.Single(await pg.RecordsOfAsync(order));
            if (rec.Status == PaymentStatuses.Reembolsado)
                Assert.Equal((true, true), (c.Approved, r.Refunded));   // cobro primero y despues devuelto
            else
                Assert.Equal((PaymentStatuses.Anulado, false, PaymentRules.VoidedReason, false),
                    (rec.Status, c.Approved, c.Reason, r.Refunded));      // anulado primero: el cobro se rechazo
        }
    }

    /// Espera activa corta (Task.Delay no baja de ~15 ms en Windows).
    private static void SpinFor(TimeSpan time)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < time) Thread.SpinWait(20);
    }

    // ---- Motivo del rechazo: lista cerrada (CHECK de PaymentRecord) ----

    [Theory]
    [InlineData("Rechazado", "tarjeta vencida")]   // texto libre
    [InlineData("Rechazado", null)]                // rechazo sin motivo
    [InlineData("Aprobado", "ImporteRechazado")]   // motivo en un cobro aprobado
    public async Task El_motivo_es_de_una_lista_cerrada_y_solo_en_los_rechazos(string status, string? reason)
    {
        await using var db = pg.NewContext();
        db.Payments.Add(new PaymentRecord { OrderId = Guid.NewGuid(), AmountCents = 999, Status = status, Reason = reason });

        var ex = await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(() => db.SaveChangesAsync());

        Assert.Equal("23514", Assert.IsType<Npgsql.PostgresException>(ex.InnerException).SqlState);
    }

    [Fact]
    public void El_motivo_guardado_es_un_codigo_y_no_texto_libre() =>
        Assert.Equal("ImporteRechazado", PaymentRules.RejectedReason);

    [Fact]
    public async Task Devolucion_con_pedido_vacio_o_importe_no_positivo_se_rechaza_sin_registrar()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => RefundAsync(Guid.Empty, 100));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => RefundAsync(Guid.NewGuid(), 0));
        var order = Guid.NewGuid();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => RefundAsync(order, -5));
        Assert.Empty(await pg.RecordsOfAsync(order));
    }
}
