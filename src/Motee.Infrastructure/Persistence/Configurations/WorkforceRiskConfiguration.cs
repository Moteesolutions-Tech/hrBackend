using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Tenants;
using Motee.Domain.Workforce;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class WorkforceRiskRecordConfiguration
    : IEntityTypeConfiguration<WorkforceRiskRecord>
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    // Compared by serialising, like every other jsonb column here — which is why the
    // service replaces the snapshot rather than mutating it: a mutation in place leaves
    // the comparer seeing no change and the save does nothing.
    private static readonly ValueComparer<DetectedRisk> Comparer =
        new(
            (left, right) => JsonSerializer.Serialize(left, Options)
                == JsonSerializer.Serialize(right, Options),
            value => JsonSerializer.Serialize(value, Options).GetHashCode(),
            value => JsonSerializer.Deserialize<DetectedRisk>(
                JsonSerializer.Serialize(value, Options), Options)!);

    public void Configure(EntityTypeBuilder<WorkforceRiskRecord> builder)
    {
        builder.ToTable("workforce_risk_records");
        builder.HasKey(record => record.Id);

        // The id the detection engine produces: "kpi-below-target:{branch}:training" is
        // the longest shape, and 200 leaves room for a rule id nobody has written yet.
        builder.Property(record => record.RiskId).HasMaxLength(200).IsRequired();
        builder.Property(record => record.RuleId).HasMaxLength(60).IsRequired();

        builder.Property(record => record.Snapshot)
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, Options),
                json => JsonSerializer.Deserialize<DetectedRisk>(json, Options)!,
                Comparer)
            .IsRequired();

        builder.Property(record => record.Recommendation).HasMaxLength(RiskRegister.LongestNote);
        builder.Property(record => record.DismissReason).HasMaxLength(RiskRegister.LongestNote);
        builder.Property(record => record.ClosureEvidence).HasMaxLength(RiskRegister.LongestNote);
        builder.Property(record => record.ClosureFingerprint).HasMaxLength(2000);

        builder.Property(record => record.Outcome).HasConversion<string>().HasMaxLength(30);

        builder.Property(record => record.MetricAtClose).HasPrecision(18, 4);

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(record => record.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        // One record per risk per company. The whole design rests on this: a second row
        // for the same risk id is two answers to one question, and the register would
        // have to pick one.
        builder.HasIndex(record => new { record.TenantId, record.RiskId })
            .IsUnique()
            .HasDatabaseName("ux_workforce_risk_records_risk");

        builder.HasIndex(record => new { record.TenantId, record.RuleId })
            .HasDatabaseName("ix_workforce_risk_records_rule");

        RowVersions.Track(builder);
    }
}

internal sealed class WorkforceRiskEventConfiguration
    : IEntityTypeConfiguration<WorkforceRiskEvent>
{
    public void Configure(EntityTypeBuilder<WorkforceRiskEvent> builder)
    {
        builder.ToTable("workforce_risk_events");
        builder.HasKey(entry => entry.Id);

        builder.Property(entry => entry.Action).HasConversion<string>().HasMaxLength(40)
            .IsRequired();

        builder.Property(entry => entry.Note).HasMaxLength(RiskRegister.LongestNote);
        builder.Property(entry => entry.ByName).HasMaxLength(200).IsRequired();

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(entry => entry.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        // CASCADE from the record. The history explains the record; with the record gone
        // there is nothing for it to explain.
        builder.HasOne<WorkforceRiskRecord>()
            .WithMany()
            .HasForeignKey(entry => entry.RecordId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(entry => new { entry.RecordId, entry.At })
            .HasDatabaseName("ix_workforce_risk_events_record");
    }
}

internal sealed class WorkforceRiskPlanConfiguration
    : IEntityTypeConfiguration<WorkforceRiskPlan>
{
    public void Configure(EntityTypeBuilder<WorkforceRiskPlan> builder)
    {
        builder.ToTable("workforce_risk_plans");
        builder.HasKey(plan => plan.Id);

        builder.Property(plan => plan.Title).HasMaxLength(300).IsRequired();

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(plan => plan.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<WorkforceRiskRecord>()
            .WithMany()
            .HasForeignKey(plan => plan.RecordId)
            .OnDelete(DeleteBehavior.Cascade);

        // One plan per attempt. The second plan for a risk is attempt two, and two rows
        // claiming the same attempt would make "which plan is running?" unanswerable.
        builder.HasIndex(plan => new { plan.RecordId, plan.Attempt })
            .IsUnique()
            .HasDatabaseName("ux_workforce_risk_plans_attempt");

        RowVersions.Track(builder);
    }
}

internal sealed class WorkforceRiskTaskConfiguration
    : IEntityTypeConfiguration<WorkforceRiskTask>
{
    public void Configure(EntityTypeBuilder<WorkforceRiskTask> builder)
    {
        builder.ToTable("workforce_risk_tasks");
        builder.HasKey(task => task.Id);

        builder.Property(task => task.Title).HasMaxLength(300).IsRequired();
        builder.Property(task => task.Description).HasMaxLength(RiskRegister.LongestNote);
        builder.Property(task => task.AssigneeName).HasMaxLength(200).IsRequired();
        builder.Property(task => task.ReviewerName).HasMaxLength(200);
        builder.Property(task => task.Note).HasMaxLength(RiskRegister.LongestNote);

        builder.Property(task => task.Priority).HasConversion<string>().HasMaxLength(20)
            .IsRequired();

        builder.Property(task => task.State).HasConversion<string>().HasMaxLength(30)
            .IsRequired();

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(task => task.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<WorkforceRiskPlan>()
            .WithMany()
            .HasForeignKey(task => task.PlanId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(task => new { task.PlanId, task.Sequence })
            .HasDatabaseName("ix_workforce_risk_tasks_plan");

        // Somebody's own list of risk work, across every plan.
        builder.HasIndex(task => new { task.TenantId, task.AssigneeEmployeeId, task.DueOn })
            .HasDatabaseName("ix_workforce_risk_tasks_assignee");

        RowVersions.Track(builder);
    }
}

internal sealed class WorkforceRiskSettingsConfiguration
    : IEntityTypeConfiguration<WorkforceRiskSettings>
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    private static readonly ValueComparer<RiskRuleSettings> Comparer =
        new(
            (left, right) => JsonSerializer.Serialize(left, Options)
                == JsonSerializer.Serialize(right, Options),
            value => JsonSerializer.Serialize(value, Options).GetHashCode(),
            value => JsonSerializer.Deserialize<RiskRuleSettings>(
                JsonSerializer.Serialize(value, Options), Options)!);

    public void Configure(EntityTypeBuilder<WorkforceRiskSettings> builder)
    {
        builder.ToTable("workforce_risk_settings");
        builder.HasKey(settings => settings.Id);

        builder.Property(settings => settings.Thresholds)
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, Options),
                json => JsonSerializer.Deserialize<RiskRuleSettings>(json, Options)!,
                Comparer)
            .IsRequired();

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(settings => settings.TenantId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(settings => settings.TenantId)
            .IsUnique()
            .HasDatabaseName("ux_workforce_risk_settings_tenant");

        RowVersions.Track(builder);
    }
}
