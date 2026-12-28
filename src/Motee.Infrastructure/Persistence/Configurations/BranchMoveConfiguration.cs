using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Organisation;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class BranchMoveConfiguration : IEntityTypeConfiguration<BranchMove>
{
    public void Configure(EntityTypeBuilder<BranchMove> builder)
    {
        builder.ToTable("branch_moves");

        builder.HasKey(move => move.Id);

        foreach (string property in (string[])
        [
            nameof(BranchMove.Kind),
            nameof(BranchMove.Status),
        ])
        {
            builder.Property(property).HasConversion<string>().HasMaxLength(30).IsRequired();
        }

        builder.Property(move => move.FromJobTitle).HasMaxLength(200);

        builder.Property(move => move.ToJobTitle).HasMaxLength(200);

        builder.Property(move => move.Reason).HasMaxLength(1000);

        builder.HasIndex(move => new { move.TenantId, move.EmployeeId });

        // What the hourly sweep asks for: approved, not yet written onto the employee.
        // Partial, because that is a handful of rows out of the whole posting history of
        // a company and a full index on a date would be read for nothing.
        builder.HasIndex(move => new { move.TenantId, move.EffectiveDate })
            .HasFilter("status = 'Approved' AND applied_at IS NULL")
            .HasDatabaseName("ix_branch_moves_due");

        // At most one move may be waiting on a decision for a given employee.
        //
        // Enforced here rather than only in the service, because the check and the insert
        // are two statements: two people raising a transfer in the same second would both
        // read "nothing pending" and both write one, leaving the record with two live
        // chains and no answer to where the person is going.
        builder.HasIndex(move => new { move.TenantId, move.EmployeeId })
            .HasFilter("status = 'PendingApproval'")
            .IsUnique()
            .HasDatabaseName("ux_branch_moves_one_pending");
    }
}
