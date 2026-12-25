using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Reports;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class SavedReportConfiguration : IEntityTypeConfiguration<SavedReport>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public void Configure(EntityTypeBuilder<SavedReport> builder)
    {
        builder.ToTable("saved_reports");

        builder.HasKey(report => report.Id);

        builder.Property(report => report.Name)
            .HasMaxLength(SavedReports.LongestName)
            .IsRequired();

        builder.Property(report => report.Description).HasMaxLength(1000);
        builder.Property(report => report.Dataset).HasMaxLength(60).IsRequired();

        // The report's own shape, stored as jsonb. Owned by the definition and never
        // read apart from it, so a child table would buy nothing but joins.
        //
        // Both need an explicit comparer: without one EF compares by reference, so
        // mutating the list in place is not detected and the save does nothing.
        builder.Property(report => report.Columns)
            .HasColumnName("columns")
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

        builder.Property(report => report.Filters)
            .HasColumnName("filters")
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, Json),
                json => JsonSerializer.Deserialize<Dictionary<string, string?>>(json, Json)!,
                new ValueComparer<Dictionary<string, string?>>(
                    (left, right) => JsonSerializer.Serialize(left, Json)
                        == JsonSerializer.Serialize(right, Json),
                    value => JsonSerializer.Serialize(value, Json).GetHashCode(
                        StringComparison.Ordinal),
                    value => JsonSerializer.Deserialize<Dictionary<string, string?>>(
                        JsonSerializer.Serialize(value, Json), Json)!));

        // The Studio's own setup, held as raw jsonb text. No value converter and no
        // comparer: the property is a string, so EF already detects a change to it, and
        // the column is jsonb only so the database can read into it if anybody ever
        // needs to — nothing in this codebase does.
        builder.Property(report => report.Definition)
            .HasColumnName("definition")
            .HasColumnType("jsonb");

        // One name per tenant: two reports called "Headcount" is a picker nobody can
        // use, and the figures behind them differ.
        builder.HasIndex(report => new { report.TenantId, report.Name }).IsUnique();
    }
}
