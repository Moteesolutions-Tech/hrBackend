using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Leave;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class LeaveSchemeConfiguration : IEntityTypeConfiguration<LeaveScheme>
{
    // Enums as strings, like every other jsonb column here. Stored as integers they
    // read as 0 and 1 in the database and silently change meaning if anybody ever
    // reorders the enum — a scheme's entitlements would then be in weeks.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public void Configure(EntityTypeBuilder<LeaveScheme> builder)
    {
        builder.ToTable("leave_schemes");

        builder.HasKey(scheme => scheme.Id);

        RowVersions.Track(builder);

        builder.Property(scheme => scheme.Name).HasMaxLength(200).IsRequired();
        builder.Property(scheme => scheme.Description).HasMaxLength(2000);
        builder.Property(scheme => scheme.Reference).HasMaxLength(100);

        builder.Property(scheme => scheme.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(scheme => scheme.PublicHolidays).HasConversion<string>().HasMaxLength(20);
        builder.Property(scheme => scheme.PartTimeFormula).HasConversion<string>().HasMaxLength(20);

        builder.Property(scheme => scheme.MaxServiceExtraDays).HasPrecision(6, 2);
        builder.Property(scheme => scheme.FullTimeDaysPerWeek).HasPrecision(4, 2);
        builder.Property(scheme => scheme.FullTimeWeeklyHours).HasPrecision(5, 2);

        // Owned collections as jsonb. They are read only with the scheme and have no
        // identity outside it, so child tables would buy nothing but joins.
        //
        // Each needs an explicit comparer: without one EF compares the lists by
        // reference, so mutating an entitlement in place is not detected and the save
        // does nothing. The codebase's rule is to replace the list rather than mutate
        // it, and the comparer is what makes a replacement register.
        AsJson<LeaveScheme, List<LeaveSchemeEntitlement>>(
            builder, scheme => scheme.Entitlements, "entitlements");

        AsJson<LeaveScheme, List<LeaveServiceIncrement>>(
            builder, scheme => scheme.ServiceIncrements, "service_increments");

        AsJson<LeaveScheme, List<Guid>>(
            builder, scheme => scheme.EmploymentTypeIds, "employment_type_ids");

        AsJson<LeaveScheme, List<string>>(
            builder, scheme => scheme.NotifyOnRequest, "notify_on_request");

        AsJson<LeaveScheme, List<string>>(
            builder, scheme => scheme.NotifyOnApproval, "notify_on_approval");

        // One name per tenant, case-insensitively: "Standard" and "standard" are the
        // same scheme to whoever is reading the list.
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

internal sealed class LeaveSchemeEnrolmentConfiguration
    : IEntityTypeConfiguration<LeaveSchemeEnrolment>
{
    public void Configure(EntityTypeBuilder<LeaveSchemeEnrolment> builder)
    {
        builder.ToTable("leave_scheme_enrolments");

        builder.HasKey(enrolment => enrolment.Id);

        // Restricted rather than cascaded: deleting a scheme somebody is on would
        // leave their balance uncomputable, so the service archives instead and this
        // refuses the shortcut.
        builder.HasOne<LeaveScheme>()
            .WithMany()
            .HasForeignKey(enrolment => enrolment.SchemeId)
            .OnDelete(DeleteBehavior.Restrict);

        // The question the balance engine asks on every read.
        builder.HasIndex(enrolment => new
        {
            enrolment.TenantId,
            enrolment.EmployeeId,
            enrolment.EffectiveFrom,
        });
    }
}
