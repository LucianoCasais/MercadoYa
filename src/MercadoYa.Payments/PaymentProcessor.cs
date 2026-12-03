using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MercadoYa.Payments;

/// Regla del cobro SIMULADO (el acta excluye pasarelas reales). Para poder probar el rechazo desde la tienda:
/// los importes cuyos centavos terminan en 999 se rechazan (por ejemplo un producto de $ 9,99); el resto se aprueba.
/// Los motivos de rechazo son codigos de una lista cerrada (como Order.Reason), no texto libre. Cualquier RECHAZADO termina
/// en el pedido como PagoFallido (ver docs/grpc-pagos.md).
public static class PaymentRules
{
    /// La regla del cobro simulado rechazo el importe. Es el unico motivo que se guarda (CHECK de PaymentRecord.Reason).
    public const string RejectedReason = "ImporteRechazado";
    /// Respuesta a un cobro repetido de un pedido cuyo cobro ya se devolvio (no se guarda: el registro queda Reembolsado).
    public const string RefundedReason = "CobroReembolsado";
    /// Respuesta al cobro de un pedido anulado, al que se le pidio la devolucion antes de cobrar (el registro queda Anulado).
    public const string VoidedReason = "PedidoAnulado";

    public static bool IsRejected(long amountCents) => amountCents % 1000 == 999;
}

/// Resultado de un cobro. Replayed = true cuando el pedido ya tenia registro y se devolvio el resultado guardado.
public sealed record ChargeResult(bool Approved, string? Reason, bool Replayed);

/// Resultado de una devolucion. Refunded = la plata se devolvio (en esta llamada o en una anterior); false = no habia un
/// cobro aprobado que devolver. Replayed = el pedido ya estaba resuelto (devuelto, rechazado o anulado) y no se cambio nada.
public sealed record RefundResult(bool Refunded, bool Replayed);

/// El pedido ya tiene un registro por OTRO importe: no es un reintento sino un error de quien llama.
public sealed class PaymentConflictException(Guid orderId, long registeredCents, long requestedCents, string action = "cobrar")
    : Exception($"El pedido {orderId} ya tiene un cobro por {registeredCents} centavos; no se puede {action} {requestedCents}.")
{
    public Guid OrderId { get; } = orderId;
}

/// Cobro simulado y devolucion, idempotentes por pedido.
/// - Primer cobro: se decide con PaymentRules y se guarda en PaymentRecord.
/// - Repeticion (reintento del worker, mensaje duplicado): devuelve EXACTAMENTE el resultado guardado, sin cobrar de nuevo.
/// - Dos cobros simultaneos del mismo pedido: el indice unico de OrderId deja pasar uno solo; el otro lee el ganador.
/// - Devolucion: ver RefundAsync.
public sealed class PaymentProcessor(PaymentsDbContext db, ILogger<PaymentProcessor> logger)
{
    private const int MaxRefundAttempts = 3;

    public async Task<ChargeResult> ChargeAsync(Guid orderId, long amountCents, CancellationToken ct)
    {
        Validate(orderId, amountCents);

        var existing = await FindAsync(orderId, ct);
        if (existing is not null) return Replay(existing, amountCents);

        var rejected = PaymentRules.IsRejected(amountCents);
        var record = new PaymentRecord
        {
            OrderId = orderId,
            AmountCents = amountCents,
            Status = rejected ? PaymentStatuses.Rechazado : PaymentStatuses.Aprobado,
            Reason = rejected ? PaymentRules.RejectedReason : null,
        };
        db.Payments.Add(record);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            // Otro cobro (o una devolucion que anulo el pedido) gano la carrera entre la lectura y el INSERT: se devuelve lo suyo.
            db.ChangeTracker.Clear();
            var winner = await FindAsync(orderId, ct)
                         ?? throw new InvalidOperationException($"El cobro del pedido {orderId} choco con otro y no aparece en la base.");
            return Replay(winner, amountCents);
        }

        logger.LogInformation("Cobro {Status} del pedido {OrderId} por {AmountCents} centavos", record.Status, orderId, amountCents);
        return new ChargeResult(!rejected, record.Reason, Replayed: false);
    }

    /// Devolucion del cobro de un pedido (cancelacion del admin o pedido vencido). Siempre por el total cobrado.
    /// - Cobro Aprobado: pasa a Reembolsado con un UPDATE condicional; de dos devoluciones simultaneas, devuelve una sola.
    /// - Ya Reembolsado: mismo resultado sin devolver otra vez. Rechazado o Anulado: no hay nada que devolver.
    /// - Sin cobro: el pedido queda Anulado. Si despues llega un cobro atrasado (un worker que todavia procesaba el pedido),
    ///   encuentra el registro y se rechaza en vez de cobrar. Si ese cobro gana la carrera del INSERT, la devolucion se
    ///   repite y lo encuentra Aprobado.
    public async Task<RefundResult> RefundAsync(Guid orderId, long amountCents, CancellationToken ct)
    {
        Validate(orderId, amountCents);

        for (var attempt = 1; attempt <= MaxRefundAttempts; attempt++)
        {
            var refunded = await db.Payments
                .Where(p => p.OrderId == orderId && p.Status == PaymentStatuses.Aprobado && p.AmountCents == amountCents)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Status, PaymentStatuses.Reembolsado)
                    .SetProperty(p => p.RefundedAt, DateTimeOffset.UtcNow), ct);
            if (refunded == 1)
            {
                logger.LogInformation("Cobro del pedido {OrderId} reembolsado: {AmountCents} centavos", orderId, amountCents);
                return new RefundResult(Refunded: true, Replayed: false);
            }

            var existing = await FindAsync(orderId, ct);
            if (existing is null)
            {
                if (await TryVoidAsync(orderId, amountCents, ct)) return new RefundResult(Refunded: false, Replayed: false);
                continue;   // un cobro del mismo pedido entro primero: la proxima vuelta lo devuelve
            }
            if (existing.AmountCents != amountCents)
                throw new PaymentConflictException(orderId, existing.AmountCents, amountCents, "devolver");
            if (existing.Status != PaymentStatuses.Aprobado)
            {
                logger.LogInformation("Devolucion repetida del pedido {OrderId}: ya estaba {Status}", orderId, existing.Status);
                return new RefundResult(Refunded: existing.Status == PaymentStatuses.Reembolsado, Replayed: true);
            }
            // Aprobado con el mismo importe: el cobro aparecio despues del UPDATE. Se repite y ahora lo encuentra.
        }
        throw new InvalidOperationException($"La devolucion del pedido {orderId} no termino tras {MaxRefundAttempts} intentos por cobros simultaneos.");
    }

    /// Registra el pedido como Anulado (no tenia cobro). false si un cobro del mismo pedido se registro antes.
    private async Task<bool> TryVoidAsync(Guid orderId, long amountCents, CancellationToken ct)
    {
        db.Payments.Add(new PaymentRecord { OrderId = orderId, AmountCents = amountCents, Status = PaymentStatuses.Anulado });
        try
        {
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Pedido {OrderId} anulado sin cobro: un cobro posterior se rechaza", orderId);
            return true;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    private static void Validate(Guid orderId, long amountCents)
    {
        if (orderId == Guid.Empty) throw new ArgumentException("El pedido es obligatorio.", nameof(orderId));
        if (amountCents <= 0) throw new ArgumentOutOfRangeException(nameof(amountCents), "El importe debe ser mayor a 0.");
    }

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    private Task<PaymentRecord?> FindAsync(Guid orderId, CancellationToken ct) =>
        db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.OrderId == orderId, ct);

    /// Cobro de un pedido que ya tiene registro: nunca cobra de nuevo. Un cobro devuelto o un pedido anulado se informan
    /// como rechazados, con su motivo.
    private ChargeResult Replay(PaymentRecord p, long requestedCents)
    {
        if (p.AmountCents != requestedCents) throw new PaymentConflictException(p.OrderId, p.AmountCents, requestedCents);
        logger.LogInformation("Cobro repetido del pedido {OrderId}: se devuelve el resultado guardado ({Status})", p.OrderId, p.Status);
        return p.Status switch
        {
            PaymentStatuses.Aprobado => new ChargeResult(true, null, Replayed: true),
            PaymentStatuses.Reembolsado => new ChargeResult(false, PaymentRules.RefundedReason, Replayed: true),
            PaymentStatuses.Anulado => new ChargeResult(false, PaymentRules.VoidedReason, Replayed: true),
            _ => new ChargeResult(false, p.Reason, Replayed: true),
        };
    }
}
