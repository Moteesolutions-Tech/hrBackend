using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Attendance;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class AttendanceDeductionPolicyConfiguration
    : IEntityTypeConfiguration<AttendanceDeductionPolicy>
{
    public void Configure(EntityTypeBuilder<AttendanceDeductionPolicy> builder)
    {
        builder.ToTable("attendance_deduction_policies");

        builder.HasKey(policy => policy.Id);

        builder.Property(policy => policy.Currency).HasMaxLength(3);

        // The three rules as columns rather than owned jsonb. There are exactly three
        // kinds of lapse, they are always read together, and columns let the database
        // check that none of the amounts is negative — which jsonb could not.
        Rule(builder, policy => policy.Late, "late");
        Rule(builder, policy => policy.Absence, "absence");
        Rule(builder, policy => policy.EarlyDeparture, "early");

        // One policy per tenant: two would make "what does being late cost" a question
        // with two answers.
        builder.HasIndex(policy => policy.TenantId).IsUnique();
    }

    private static void Rule(
        EntityTypeBuilder<AttendanceDeductionPolicy> builder,
        System.Linq.Expressions.Expression<Func<AttendanceDeductionPolicy, DeductionRule?>> rule,
        string prefix) =>
        builder.OwnsOne(rule, owned =>
        {
            owned.Property(value => value.Enabled).HasColumnName($"{prefix}_enabled");
            owned.Property(value => value.Basis)
                .HasColumnName($"{prefix}_basis")
                .HasConversion<string>()
                .HasMaxLength(20);
            owned.Property(value => value.Amount)
                .HasColumnName($"{prefix}_amount")
                .HasPrecision(12, 2);
        });
}

internal sealed class PresenceCheckSettingsConfiguration
    : IEntityTypeConfiguration<PresenceCheckSettings>
{
    public void Configure(EntityTypeBuilder<PresenceCheckSettings> builder)
    {
        builder.ToTable("presence_check_settings");

        builder.HasKey(settings => settings.Id);

        builder.HasIndex(settings => settings.TenantId).IsUnique();
    }
}

internal sealed class PresencePromptConfiguration : IEntityTypeConfiguration<PresencePrompt>
{
    public void Configure(EntityTypeBuilder<PresencePrompt> builder)
    {
        builder.ToTable("presence_prompts");

        builder.HasKey(prompt => prompt.Id);

        builder.Property(prompt => prompt.Outcome).HasConversion<string>().HasMaxLength(20);

        builder.HasIndex(prompt => new
        {
            prompt.TenantId,
            prompt.EmployeeId,
            prompt.SessionDate,
            prompt.TriggeredAt,
        });
    }
}
