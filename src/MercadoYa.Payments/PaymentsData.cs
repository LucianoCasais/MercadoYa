using Microsoft.EntityFrameworkCore;

namespace MercadoYa.Payments;

/// Valores de PaymentRecord.Status (los mismos que el CHECK de infra/postgres/init/04-payments-schema.sql).
public static class PaymentStatuses
{
    public const string Aprobado = "Aprobado";
    public const string Rechazado = "Rechazado";
    /// Cobro aprobado que despues se devolvio (cancelacion del pedido o pedido vencido).
    public const string Reembolsado = "Reembolsado";
    /// Se pidio la devolucion antes de que hubiera cobro: un cobro posterior del pedido se rechaza.
    public const string Anulado = "Anulado";
}

/// Un registro por pedido. La unicidad de OrderId en la base es lo que hace idempotentes al cobro y a la devolucion.
public sealed class PaymentRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrderId { get; set; }
    public long AmountCents { get; set; }
    public string Status { get; set; } = "";
    public string? Reason { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// Momento de la devolucion; solo tiene valor si Status = Reembolsado (CHECK en la base).
    public DateTimeOffset? RefundedAt { get; set; }
}

/// BD propia del servicio de pagos (database per service): nadie mas lee ni escribe esta base.
/// El esquema lo crea 04-payments-schema.sql; este contexto solo lo mapea (sin migraciones).
public sealed class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options)
{
    public DbSet<PaymentRecord> Payments => Set<PaymentRecord>();

    protected override void OnModelCreating(ModelBuilder m) =>
        m.Entity<PaymentRecord>(e =>
        {
            e.ToTable("PaymentRecord");
            e.HasIndex(x => x.OrderId).IsUnique();
            e.Property(x => x.Status).HasMaxLength(12);
            e.Property(x => x.Reason).HasMaxLength(20);
        });
}
