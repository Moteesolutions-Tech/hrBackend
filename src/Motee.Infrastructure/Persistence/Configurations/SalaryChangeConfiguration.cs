using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Compensation;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class SalaryChangeConfiguration : IEntityTypeConfiguration<SalaryChange>
{
    public void Configure(EntityTypeBuilder<SalaryChange> builder)
    {
        builder.ToTable("salary_changes");

        builder.HasKey(change => change.Id);

        foreach (string property in (string[])
        [
            nameof(SalaryChange.ChangeType),
            nameof(SalaryChange.Status),
            nameof(SalaryChange.Period),
        ])
        {
            builder.Property(property).HasConversion<string>().HasMaxLength(30).IsRequired();
        }

        builder.Property(change => change.PreviousPeriod)
            .HasConversion<string>()
            .HasMaxLength(30);

        // Money, not a measurement. 18,2 matches every other amount here; a float
        // would make two equal salaries compare unequal.
        builder.Property(change => change.NewAmount).HasPrecision(18, 2).IsRequired();

        builder.Property(change => change.PreviousAmount).HasPrecision(18, 2);

        builder.Property(change => change.Currency).HasMaxLength(3).IsRequired();

        builder.Property(change => change.Reason).HasMaxLength(1000);

        builder.HasIndex(change => new { change.TenantId, change.EmployeeId });

        // At most one change may be waiting on a decision for a given employee.
        //
        // Enforced here rather than only in the service, because the check and the
        // insert are two statements: two approvers raising a change in the same
        // second would both read "nothing pending" and both write one, leaving the
        // record with two live chains and no way to say which one is their pay.
        builder.HasIndex(change => new { change.TenantId, change.EmployeeId })
            .HasFilter("status = 'PendingApproval'")
            .IsUnique()
            .HasDatabaseName("ux_salary_changes_one_pending");
    }
}
