using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Offboarding;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class OffboardingRecordConfiguration : IEntityTypeConfiguration<OffboardingRecord>
{
    public void Configure(EntityTypeBuilder<OffboardingRecord> builder)
    {
        builder.ToTable("offboarding_records");

        builder.HasKey(record => record.Id);

        RowVersions.Track(builder);

        // Text, like every other enum here: readable in psql, and reordering the enum
        // cannot silently relabel why somebody left.
        builder.Property(record => record.Status)
            .HasConversion<string>().HasMaxLength(20).IsRequired();

        builder.Property(record => record.ExitReason)
            .HasConversion<string>().HasMaxLength(20).IsRequired();

        builder.Property(record => record.Notes).HasMaxLength(2000);
        builder.Property(record => record.DecisionReason).HasMaxLength(1000);
        builder.Property(record => record.ExitInterviewNotes).HasMaxLength(4000);
        builder.Property(record => record.RehireNote).HasMaxLength(1000);

        // RESTRICT, not CASCADE. Deleting an employee must not erase the record of them
        // leaving — that record is often the only thing that explains the gap.
        builder.HasOne<Domain.Employees.Employee>()
            .WithMany()
            .HasForeignKey(record => record.EmployeeId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(record => new { record.TenantId, record.Status })
            .HasDatabaseName("ix_offboarding_tenant_status");

        // No foreign key to the approval instance, matching onboarding and sickness: the
        // link is one-way, a module knows its approval and the engine knows nothing of
        // its modules, and a constraint here would be the engine's schema depending on
        // offboarding's. Indexed because the observer arrives holding the approval and
        // has to find the record from it.
        builder.HasIndex(record => record.ApprovalInstanceId)
            .HasDatabaseName("ix_offboarding_approval");

        // One live exit per person. A filtered unique index rather than a check in code
        // alone, because two clicks a second apart both pass the check and the second
        // insert is what has to fail.
        builder.HasIndex(record => record.EmployeeId)
            .HasDatabaseName("ix_offboarding_employee_open")
            .IsUnique()
            .HasFilter("status IN ('Pending', 'Approved', 'InProgress')");
    }
}

internal sealed class OffboardingClearanceItemConfiguration
    : IEntityTypeConfiguration<OffboardingClearanceItem>
{
    public void Configure(EntityTypeBuilder<OffboardingClearanceItem> builder)
    {
        builder.ToTable("offboarding_clearance_items");

        builder.HasKey(item => item.Id);

        builder.Property(item => item.Label).HasMaxLength(200).IsRequired();
        builder.Property(item => item.Department).HasMaxLength(100).IsRequired();
        builder.Property(item => item.Notes).HasMaxLength(1000);

        // CASCADE here, unlike the employee link: a clearance item has no meaning apart
        // from the exit it belongs to.
        builder.HasOne<OffboardingRecord>()
            .WithMany()
            .HasForeignKey(item => item.OffboardingRecordId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(item => item.OffboardingRecordId)
            .HasDatabaseName("ix_offboarding_clearance_record");
    }
}

internal sealed class OffboardingHandoverConfiguration
    : IEntityTypeConfiguration<OffboardingHandover>
{
    public void Configure(EntityTypeBuilder<OffboardingHandover> builder)
    {
        builder.ToTable("offboarding_handovers");

        builder.HasKey(handover => handover.Id);

        builder.Property(handover => handover.Notes).HasMaxLength(Handovers.LongestNotes);

        // CASCADE, like the clearance items: a handover has no meaning apart from the
        // exit it belongs to.
        builder.HasOne<OffboardingRecord>()
            .WithMany()
            .HasForeignKey(handover => handover.OffboardingRecordId)
            .OnDelete(DeleteBehavior.Cascade);

        // RESTRICT on the successor, not CASCADE. Deleting the person who took the work
        // on must not erase the record that they did — and a successor who themselves
        // leaves is exactly when somebody asks who it went to.
        builder.HasOne<Domain.Employees.Employee>()
            .WithMany()
            .HasForeignKey(handover => handover.SuccessorEmployeeId)
            .OnDelete(DeleteBehavior.Restrict);

        // One per exit. A second would be a second answer to "is a handover required",
        // and whichever was read first would decide whether the exit can be signed off.
        builder.HasIndex(handover => handover.OffboardingRecordId)
            .HasDatabaseName("ix_offboarding_handover_record")
            .IsUnique();
    }
}

internal sealed class OffboardingHandoverStepConfiguration
    : IEntityTypeConfiguration<OffboardingHandoverStep>
{
    public void Configure(EntityTypeBuilder<OffboardingHandoverStep> builder)
    {
        builder.ToTable("offboarding_handover_steps");

        builder.HasKey(step => step.Id);

        builder.Property(step => step.Label).HasMaxLength(Handovers.LongestLabel).IsRequired();

        builder.HasOne<OffboardingHandover>()
            .WithMany()
            .HasForeignKey(step => step.HandoverId)
            .OnDelete(DeleteBehavior.Cascade);

        // Read as a set, in order, on every handover read.
        builder.HasIndex(step => new { step.HandoverId, step.Sequence })
            .HasDatabaseName("ix_offboarding_handover_step_order");
    }
}
