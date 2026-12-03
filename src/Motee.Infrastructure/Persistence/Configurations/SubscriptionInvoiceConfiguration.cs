using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Settings;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class SubscriptionInvoiceConfiguration
    : IEntityTypeConfiguration<SubscriptionInvoice>
{
    public void Configure(EntityTypeBuilder<SubscriptionInvoice> builder)
    {
        builder.ToTable("subscription_invoices");

        builder.HasKey(invoice => invoice.Id);

        builder.Property(invoice => invoice.Number).HasMaxLength(50).IsRequired();
        builder.Property(invoice => invoice.Currency).HasMaxLength(3).IsRequired();
        builder.Property(invoice => invoice.ExternalReference).HasMaxLength(100);

        builder.Property(invoice => invoice.Status).HasConversion<string>().HasMaxLength(20);

        // One number per tenant: two invoices sharing a number is a dispute nobody can
        // settle.
        builder.HasIndex(invoice => new { invoice.TenantId, invoice.Number }).IsUnique();

        builder.HasIndex(invoice => new { invoice.TenantId, invoice.IssuedOn });
    }
}
