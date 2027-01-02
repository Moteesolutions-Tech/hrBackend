using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Sickness;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class SicknessSchemeConfiguration : IEntityTypeConfiguration<SicknessScheme>
{
    // Enums as strings, like every other jsonb column here. Stored as integers they read
    // as 0 and 1 in the database and silently change meaning if anybody reorders the
    // enum — a scheme's steps would then be measured in weeks.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public void Configure(EntityTypeBuilder<SicknessScheme> builder)
    {
        builder.ToTable("sickness_schemes");

        builder.HasKey(scheme => scheme.Id);

        builder.Property(scheme => scheme.Name).HasMaxLength(200).IsRequired();
        builder.Property(scheme => scheme.Description).HasMaxLength(2000);
        builder.Property(scheme => scheme.Reference).HasMaxLength(100);
        builder.Property(scheme => scheme.PayrollCode).HasMaxLength(50);

        builder.Property(scheme => scheme.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(scheme => scheme.Period).HasConversion<string>().HasMaxLength(20);
        builder.Property(scheme => scheme.Unit).HasConversion<string>().HasMaxLength(20);
        builder.Property(scheme => scheme.PartTimeFormula)
            .HasConversion<string>().HasMaxLength(20);
        builder.Property(scheme => scheme.PublicHolidays)
            .HasConversion<string>().HasMaxLength(20);
        builder.Property(scheme => scheme.ReturnToWork)
            .HasConversion<string>().HasMaxLength(20);

        builder.Property(scheme => scheme.FullTimeDaysPerWeek).HasPrecision(4, 2);
        builder.Property(scheme => scheme.FullTimeWeeklyHours).HasPrecision(5, 2);

        // Owned collections as jsonb. They are read only with the scheme and have no
        // identity outside it, so child tables would buy nothing but joins.
        //
        // Each needs an explicit comparer: without one EF compares the lists by
        // reference, so mutating a step in place is not detected and the save does
        // nothing. The codebase's rule is to replace the list rather than mutate it, and
        // the comparer is what makes a replacement register.
        AsJson<SicknessScheme, List<SicknessSchemeStep>>(
            builder, scheme => scheme.Steps, "steps");

        AsJson<SicknessScheme, List<SicknessServiceBand>>(
            builder, scheme => scheme.ServiceBands, "service_bands");

        AsJson<SicknessScheme, List<Guid>>(
            builder, scheme => scheme.EmploymentTypeIds, "employment_type_ids");

        AsJson<SicknessScheme, List<string>>(
            builder, scheme => scheme.NotifyOnSick, "notify_on_sick");

        AsJson<SicknessScheme, List<string>>(
            builder, scheme => scheme.NotifyOnReturn, "notify_on_return");

        builder.HasIndex(scheme => new { scheme.TenantId, scheme.Name }).IsUnique();
    }

    private static void AsJson<TEntity, TList>(
        EntityTypeBuilder<TEntity> builder,
        System.Linq.Expressions.Expression<Func<TEntity, TList>> property,
        string column)
        where TEntity : class
        where TList : class =>
        builder.Property(property)
            .HasColumnName(column)
            .HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, Json),
                json => JsonSerializer.Deserialize<TList>(json, Json)!,
                new ValueComparer<TList>(
                    (left, right) => JsonSerializer.Serialize(left, Json)
                        == JsonSerializer.Serialize(right, Json),
                    value => JsonSerializer.Serialize(value, Json).GetHashCode(
                        StringComparison.Ordinal),
                    value => JsonSerializer.Deserialize<TList>(
                        JsonSerializer.Serialize(value, Json), Json)!));
}

internal sealed class SicknessSchemeEnrolmentConfiguration
    : IEntityTypeConfiguration<SicknessSchemeEnrolment>
{
    public void Configure(EntityTypeBuilder<SicknessSchemeEnrolment> builder)
    {
        builder.ToTable("sickness_scheme_enrolments");

        builder.HasKey(enrolment => enrolment.Id);

        // Restricted rather than cascaded: deleting a scheme somebody is on would leave
        // their entitlement uncomputable, so the service archives instead and this
        // refuses the shortcut.
        builder.HasOne<SicknessScheme>()
            .WithMany()
            .HasForeignKey(enrolment => enrolment.SchemeId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(enrolment => new
        {
            enrolment.TenantId,
            enrolment.EmployeeId,
            enrolment.EffectiveFrom,
        });
    }
}

internal sealed class StatutorySickPayRateConfiguration
    : IEntityTypeConfiguration<StatutorySickPayRate>
{
    public void Configure(EntityTypeBuilder<StatutorySickPayRate> builder)
    {
        builder.ToTable("statutory_sick_pay_rates");

        builder.HasKey(rate => rate.Id);

        builder.Property(rate => rate.WeeklyRate).HasPrecision(12, 2);
        builder.Property(rate => rate.LowerEarningsLimit).HasPrecision(12, 2);
        builder.Property(rate => rate.EarningsPercentCap).HasPrecision(5, 2);
        builder.Property(rate => rate.Note).HasMaxLength(200);

        // One version per start date. Two rows claiming the same day would make the
        // answer depend on which the query happened to order first, and the figure a
        // payslip was built from has to come back the same every time it is asked.
        builder.HasIndex(rate => new { rate.TenantId, rate.EffectiveFrom }).IsUnique();
    }
}
