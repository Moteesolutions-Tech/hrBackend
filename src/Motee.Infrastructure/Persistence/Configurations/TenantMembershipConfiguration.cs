using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Tenants;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class TenantMembershipConfiguration : IEntityTypeConfiguration<TenantMembership>
{
    public void Configure(EntityTypeBuilder<TenantMembership> builder)
    {
        builder.ToTable("tenant_memberships");

        builder.HasKey(membership => membership.Id);

        // Stored as text, like every other enum here. A column that reads "Suspended" in
        // psql during an incident is worth more than the bytes an integer would save.
        builder.Property(membership => membership.Status)
            .HasConversion<string>()
            .HasMaxLength(20);

        builder.Property(membership => membership.StatusReason).HasMaxLength(500);

        builder.Property(membership => membership.ClosedFromStatus)
            .HasConversion<string>()
            .HasMaxLength(20);

        builder.Property(membership => membership.ClosedFromReason).HasMaxLength(500);

        // One membership per person per company. Onboarding the same address twice at the
        // same company is the mistake this stops; at a second company is what it allows.
        builder.HasIndex(membership => new { membership.UserId, membership.TenantId })
            .IsUnique();

        // Both foreign keys are declared even though neither needs a navigation
        // property, because EF orders its inserts from the model rather than from the
        // database. Without these it will happily write a membership before the tenant
        // or account it points at, in the same SaveChanges, and the only sign is a
        // foreign-key violation at runtime — registration creates all three together.
        //
        // Cascade matches the schema: deleting a company or an account takes its
        // memberships with it, since a membership means nothing without both ends.
        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(membership => membership.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<Identity.ApplicationUser>()
            .WithMany()
            .HasForeignKey(membership => membership.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(membership => membership.UserId);

        builder.HasIndex(membership => membership.TenantId);

        // An employee record belongs to one membership. Two accounts claiming the same
        // employee would make "who is this person's login" unanswerable.
        builder.HasIndex(membership => membership.EmployeeId)
            .IsUnique()
            .HasFilter("employee_id IS NOT NULL");

        // One owner per company, matching what registration already enforces.
        builder.HasIndex(membership => membership.TenantId)
            .IsUnique()
            .HasFilter("is_owner")
            .HasDatabaseName("ux_tenant_memberships_owner");

        // No query filter, and that is the point of the type — see the comment on
        // TenantMembership. The chooser reads across companies before one is chosen, so a
        // filter here would hand back an empty list and sign nobody in anywhere.
    }
}
