using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Branches;
using Motee.Domain.Employees;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class BranchPerformanceSettingsConfiguration
    : IEntityTypeConfiguration<BranchPerformanceSettings>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public void Configure(EntityTypeBuilder<BranchPerformanceSettings> builder)
    {
        builder.ToTable("branch_performance_settings");

        builder.HasKey(settings => settings.Id);

        // One row per company, enforced rather than assumed: the service reads
        // FirstOrDefault and a second row would make which targets apply a matter of
        // insertion order.
        builder.HasIndex(settings => settings.TenantId).IsUnique();

        // Both jsonb, and both need an explicit comparer: without one EF compares by
        // reference, so merging a target into the dictionary in place is not detected and
        // the save silently does nothing.
        builder.Property(settings => settings.Targets)
            .HasColumnName("targets")
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, Json),
                json => JsonSerializer.Deserialize<Dictionary<BranchKpi, decimal>>(json, Json)!,
                new ValueComparer<Dictionary<BranchKpi, decimal>>(
                    (left, right) => JsonSerializer.Serialize(left, Json)
                        == JsonSerializer.Serialize(right, Json),
                    value => JsonSerializer.Serialize(value, Json).GetHashCode(
                        StringComparison.Ordinal),
                    value => JsonSerializer.Deserialize<Dictionary<BranchKpi, decimal>>(
                        JsonSerializer.Serialize(value, Json), Json)!));

        builder.Property(settings => settings.ScoreKpis)
            .HasColumnName("score_kpis")
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, Json),
                json => JsonSerializer.Deserialize<List<BranchKpi>>(json, Json)!,
                new ValueComparer<List<BranchKpi>>(
                    (left, right) => JsonSerializer.Serialize(left, Json)
                        == JsonSerializer.Serialize(right, Json),
                    value => JsonSerializer.Serialize(value, Json).GetHashCode(
                        StringComparison.Ordinal),
                    value => JsonSerializer.Deserialize<List<BranchKpi>>(
                        JsonSerializer.Serialize(value, Json), Json)!));
    }
}

internal sealed class BranchReportScheduleConfiguration
    : IEntityTypeConfiguration<BranchReportSchedule>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public void Configure(EntityTypeBuilder<BranchReportSchedule> builder)
    {
        builder.ToTable("branch_report_schedules");

        builder.HasKey(schedule => schedule.Id);

        builder.Property(schedule => schedule.Name)
            .HasMaxLength(BranchReports.LongestName)
            .IsRequired();

        // What the hourly job reads: due work, by company, on a date. Without this every
        // run walks every schedule in the table.
        builder.HasIndex(schedule => new { schedule.TenantId, schedule.NextRunOn });

        builder.Property(schedule => schedule.BranchIds)
            .HasColumnName("branch_ids")
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, Json),
                json => JsonSerializer.Deserialize<List<Guid>>(json, Json)!,
                new ValueComparer<List<Guid>>(
                    (left, right) => JsonSerializer.Serialize(left, Json)
                        == JsonSerializer.Serialize(right, Json),
                    value => JsonSerializer.Serialize(value, Json).GetHashCode(
                        StringComparison.Ordinal),
                    value => JsonSerializer.Deserialize<List<Guid>>(
                        JsonSerializer.Serialize(value, Json), Json)!));

        builder.Property(schedule => schedule.Kpis)
            .HasColumnName("kpis")
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, Json),
                json => JsonSerializer.Deserialize<List<BranchKpi>>(json, Json)!,
                new ValueComparer<List<BranchKpi>>(
                    (left, right) => JsonSerializer.Serialize(left, Json)
                        == JsonSerializer.Serialize(right, Json),
                    value => JsonSerializer.Serialize(value, Json).GetHashCode(
                        StringComparison.Ordinal),
                    value => JsonSerializer.Deserialize<List<BranchKpi>>(
                        JsonSerializer.Serialize(value, Json), Json)!));

        builder.HasMany(schedule => schedule.Recipients)
            .WithOne()
            .HasForeignKey(recipient => recipient.ScheduleId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class BranchReportRecipientConfiguration
    : IEntityTypeConfiguration<BranchReportRecipient>
{
    public void Configure(EntityTypeBuilder<BranchReportRecipient> builder)
    {
        builder.ToTable("branch_report_recipients");

        builder.HasKey(recipient => recipient.Id);

        builder.Property(recipient => recipient.Name)
            .HasMaxLength(BranchReports.LongestRecipientName);

        builder.Property(recipient => recipient.Email).HasMaxLength(BranchReports.LongestEmail);

        builder.HasIndex(recipient => recipient.ScheduleId);

        // Restrict, not cascade. Deleting an employee must not silently shorten a
        // distribution list — somebody has to decide whether the report still goes out
        // and to whom, which is the same call the report delivery recipients make.
        builder.HasOne<Employee>()
            .WithMany()
            .HasForeignKey(recipient => recipient.EmployeeId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class BranchReportDeliveryConfiguration
    : IEntityTypeConfiguration<BranchReportDelivery>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public void Configure(EntityTypeBuilder<BranchReportDelivery> builder)
    {
        builder.ToTable("branch_report_deliveries");

        builder.HasKey(delivery => delivery.Id);

        builder.Property(delivery => delivery.ScheduleName)
            .HasMaxLength(BranchReports.LongestName)
            .IsRequired();

        builder.Property(delivery => delivery.PeriodLabel).HasMaxLength(120).IsRequired();
        builder.Property(delivery => delivery.Summary).HasMaxLength(2000);

        // No foreign key to the schedule, deliberately. A delivery outlives the schedule
        // it came from: somebody deletes a report in March and February's send still has
        // to read correctly in the log, which is also why the name is copied onto the row.
        builder.HasIndex(delivery => new { delivery.TenantId, delivery.SentAt });

        builder.Property(delivery => delivery.Recipients)
            .HasColumnName("recipients")
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, Json),
                json => JsonSerializer.Deserialize<List<string>>(json, Json)!,
                new ValueComparer<List<string>>(
                    (left, right) => JsonSerializer.Serialize(left, Json)
                        == JsonSerializer.Serialize(right, Json),
                    value => JsonSerializer.Serialize(value, Json).GetHashCode(
                        StringComparison.Ordinal),
                    value => JsonSerializer.Deserialize<List<string>>(
                        JsonSerializer.Serialize(value, Json), Json)!));
    }
}
