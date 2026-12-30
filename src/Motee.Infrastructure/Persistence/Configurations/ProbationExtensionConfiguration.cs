using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Employees;
using Motee.Domain.Tenants;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class ProbationExtensionConfiguration
    : IEntityTypeConfiguration<ProbationExtension>
{
    public void Configure(EntityTypeBuilder<ProbationExtension> builder)
    {
        builder.ToTable("probation_extensions");
        builder.HasKey(extension => extension.Id);

        builder.Property(extension => extension.Reason).HasMaxLength(1000).IsRequired();

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(extension => extension.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        // CASCADE. Unlike an exit record, an extension says nothing once the person it
        // was about is gone from the system entirely — there is no gap for it to
        // explain, because there is no employee to explain it against.
        builder.HasOne<Employee>()
            .WithMany()
            .HasForeignKey(extension => extension.EmployeeId)
            .OnDelete(DeleteBehavior.Cascade);

        // Read newest-first per person on every probation read, which is every screen
        // that asks whether somebody is still under review.
        builder.HasIndex(extension => new { extension.EmployeeId, extension.NewEndDate })
            .HasDatabaseName("ix_probation_extensions_employee");
    }
}
