using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Sickness;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class SicknessRecordConfiguration : IEntityTypeConfiguration<SicknessRecord>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public void Configure(EntityTypeBuilder<SicknessRecord> builder)
    {
        builder.ToTable("sickness_records");

        builder.HasKey(record => record.Id);

        foreach (string property in (string[])
        [
            nameof(SicknessRecord.Kind),
            nameof(SicknessRecord.StartPortion),
            nameof(SicknessRecord.EndPortion),
            nameof(SicknessRecord.Reason),
            nameof(SicknessRecord.Source),
            nameof(SicknessRecord.ApprovalStatus),
            nameof(SicknessRecord.AbsenceState),
            nameof(SicknessRecord.RtwStatus),
        ])
        {
            builder.Property(property).HasConversion<string>().HasMaxLength(30).IsRequired();
        }

        builder.Property(record => record.ExclusionCategory)
            .HasConversion<string>()
            .HasMaxLength(30);

        builder.Property(record => record.ReportedByName).HasMaxLength(200);

        // jsonb, like every other small list here: written with the row, read
        // with the row, never queried across. Fit-note status is worked out in
        // memory from these, which is the only thing that reads them.
        builder.Property(record => record.Documents)
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, Json),
                json => JsonSerializer.Deserialize<List<SicknessDocument>>(json, Json)!,
                new ValueComparer<List<SicknessDocument>>(
                    (left, right) => JsonSerializer.Serialize(left, Json)
                        == JsonSerializer.Serialize(right, Json),
                    value => JsonSerializer.Serialize(value, Json).GetHashCode(),
                    value => JsonSerializer.Deserialize<List<SicknessDocument>>(
                        JsonSerializer.Serialize(value, Json), Json)!))
            .IsRequired();

        // The two shapes every screen reads in: one person's history, and the
        // company's absences over a window.
        builder.HasIndex(record => new { record.EmployeeId, record.StartDate });

        builder.HasIndex(record => new { record.TenantId, record.StartDate });

        // The return-to-work queue.
        builder.HasIndex(record => new { record.TenantId, record.RtwStatus });
    }
}

internal sealed class SicknessSettingsConfiguration : IEntityTypeConfiguration<SicknessSettings>
{
    public void Configure(EntityTypeBuilder<SicknessSettings> builder)
    {
        builder.ToTable("sickness_settings");

        builder.HasKey(settings => settings.Id);

        // The window and its bands as one value object. Written with the row, read with
        // the row, never queried by its parts — nothing asks which companies run a
        // 26-week window.
        AbsenceJson.AsJsonb(builder.Property(settings => settings.Bradford));

        // One row per company.
        builder.HasIndex(settings => settings.TenantId)
            .HasDatabaseName("ix_sickness_settings_tenant")
            .IsUnique();
    }
}

internal sealed class AbsenceReviewCaseConfiguration : IEntityTypeConfiguration<AbsenceReviewCase>
{
    public void Configure(EntityTypeBuilder<AbsenceReviewCase> builder)
    {
        builder.ToTable("absence_review_cases");

        builder.HasKey(review => review.Id);

        foreach (string property in (string[])
        [
            nameof(AbsenceReviewCase.Trigger),
            nameof(AbsenceReviewCase.Status),
        ])
        {
            builder.Property(property).HasConversion<string>().HasMaxLength(30).IsRequired();
        }

        builder.Property(review => review.Action).HasConversion<string>().HasMaxLength(30);
        builder.Property(review => review.Outcome).HasConversion<string>().HasMaxLength(30);
        builder.Property(review => review.OutcomeNotes).HasMaxLength(4000);
        builder.Property(review => review.ScoreAtOpen).HasPrecision(8, 1);

        AbsenceJson.AsJsonb(builder.Property(review => review.Considerations));

        RecruitmentJson.AsJsonb<AbsenceReviewCase, Guid>(
            builder.Property(review => review.RecordIds));

        // The two shapes the screens read in: the company's queue newest first, and one
        // person's history, which is also how an open case is found before another is
        // opened against them.
        builder.HasIndex(review => new { review.TenantId, review.OpenedAt });

        builder.HasIndex(review => new { review.EmployeeId, review.Status });
    }
}

// Enums inside these go in by name. Stored by ordinal, inserting a band action into the
// enum later would silently repoint every saved threshold.
internal static class AbsenceJson
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static void AsJsonb<T>(PropertyBuilder<T> property) =>
        property
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, Json),
                json => JsonSerializer.Deserialize<T>(json, Json)!,
                new ValueComparer<T>(
                    (left, right) => JsonSerializer.Serialize(left, Json)
                        == JsonSerializer.Serialize(right, Json),
                    value => JsonSerializer.Serialize(value, Json)
                        .GetHashCode(StringComparison.Ordinal),
                    value => JsonSerializer.Deserialize<T>(
                        JsonSerializer.Serialize(value, Json), Json)!))
            .IsRequired();
}
