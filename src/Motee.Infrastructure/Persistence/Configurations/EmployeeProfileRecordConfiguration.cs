using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Employees;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class EmployeeQualificationConfiguration
    : IEntityTypeConfiguration<EmployeeQualification>
{
    public void Configure(EntityTypeBuilder<EmployeeQualification> builder)
    {
        builder.ToTable("employee_qualifications");

        builder.HasKey(row => row.Id);

        builder.Property(row => row.Kind).HasConversion<string>().HasMaxLength(30);
        builder.Property(row => row.Verification).HasConversion<string>().HasMaxLength(20);

        builder.Property(row => row.Title).HasMaxLength(200).IsRequired();
        builder.Property(row => row.Institution).HasMaxLength(200);
        builder.Property(row => row.FieldOfStudy).HasMaxLength(200);
        builder.Property(row => row.Grade).HasMaxLength(100);
        builder.Property(row => row.Notes).HasMaxLength(2000);

        builder.HasIndex(row => new { row.TenantId, row.EmployeeId });
    }
}

internal sealed class EmployeeLanguageConfiguration
    : IEntityTypeConfiguration<EmployeeLanguage>
{
    public void Configure(EntityTypeBuilder<EmployeeLanguage> builder)
    {
        builder.ToTable("employee_languages");

        builder.HasKey(row => row.Id);

        builder.Property(row => row.Proficiency).HasConversion<string>().HasMaxLength(20);
        builder.Property(row => row.Language).HasMaxLength(100).IsRequired();

        builder.HasIndex(row => new { row.TenantId, row.EmployeeId });
    }
}

internal sealed class EmployeeCareerAspirationConfiguration
    : IEntityTypeConfiguration<EmployeeCareerAspiration>
{
    public void Configure(EntityTypeBuilder<EmployeeCareerAspiration> builder)
    {
        builder.ToTable("employee_career_aspirations");

        builder.HasKey(row => row.Id);

        builder.Property(row => row.Timeframe).HasConversion<string>().HasMaxLength(30);
        builder.Property(row => row.Mobility).HasConversion<string>().HasMaxLength(30);

        builder.Property(row => row.Aspiration).HasMaxLength(500).IsRequired();
        builder.Property(row => row.TargetRole).HasMaxLength(200);
        builder.Property(row => row.DevelopmentNeeds).HasMaxLength(2000);

        builder.HasIndex(row => new { row.TenantId, row.EmployeeId });
    }
}

internal sealed class EmployeeBackgroundCheckConfiguration
    : IEntityTypeConfiguration<EmployeeBackgroundCheck>
{
    public void Configure(EntityTypeBuilder<EmployeeBackgroundCheck> builder)
    {
        builder.ToTable("employee_background_checks");

        builder.HasKey(row => row.Id);

        builder.Property(row => row.Kind).HasConversion<string>().HasMaxLength(30);
        builder.Property(row => row.Status).HasConversion<string>().HasMaxLength(20);

        builder.Property(row => row.Reference).HasMaxLength(100);
        builder.Property(row => row.Provider).HasMaxLength(200);
        builder.Property(row => row.Notes).HasMaxLength(2000);

        builder.HasIndex(row => new { row.TenantId, row.EmployeeId });
    }
}

internal sealed class EmployeePreferencesConfiguration
    : IEntityTypeConfiguration<EmployeePreferences>
{
    public void Configure(EntityTypeBuilder<EmployeePreferences> builder)
    {
        builder.ToTable("employee_preferences");

        builder.HasKey(row => row.Id);

        builder.Property(row => row.Language).HasMaxLength(20);
        builder.Property(row => row.TimeZoneId).HasMaxLength(100);
        builder.Property(row => row.Pronouns).HasMaxLength(50);
        builder.Property(row => row.DietaryRequirements).HasMaxLength(500);
        builder.Property(row => row.AccessibilityNeeds).HasMaxLength(1000);

        // One row per employee, enforced rather than assumed: two would make "what
        // language does Ada read in" a question with two answers.
        builder.HasIndex(row => new { row.TenantId, row.EmployeeId }).IsUnique();
    }
}
