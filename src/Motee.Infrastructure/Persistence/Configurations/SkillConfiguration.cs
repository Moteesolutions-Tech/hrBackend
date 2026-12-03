using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Skills;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class SkillConfiguration : IEntityTypeConfiguration<Skill>
{
    public void Configure(EntityTypeBuilder<Skill> builder)
    {
        builder.ToTable("skills");

        builder.HasKey(row => row.Id);

        builder.Property(row => row.Name).HasMaxLength(150).IsRequired();
        builder.Property(row => row.Category).HasConversion<string>().HasMaxLength(20);
        builder.Property(row => row.Description).HasMaxLength(1000);

        builder.HasIndex(row => new { row.TenantId, row.Name }).IsUnique();
    }
}

internal sealed class EmployeeSkillConfiguration : IEntityTypeConfiguration<EmployeeSkill>
{
    public void Configure(EntityTypeBuilder<EmployeeSkill> builder)
    {
        builder.ToTable("employee_skills");

        builder.HasKey(row => row.Id);

        builder.Property(row => row.Proficiency).HasConversion<string>().HasMaxLength(20);
        builder.Property(row => row.Notes).HasMaxLength(1000);

        // Restricted rather than cascaded: deleting a skill somebody has been assessed
        // against would erase the assessment, so the service retires the skill instead.
        builder.HasOne<Skill>()
            .WithMany()
            .HasForeignKey(row => row.SkillId)
            .OnDelete(DeleteBehavior.Restrict);

        // One assessment per person per skill. Two would make "how good is Ada at this"
        // a question with two answers, and the gap count would double-count her.
        builder.HasIndex(row => new { row.TenantId, row.EmployeeId, row.SkillId }).IsUnique();
    }
}

internal sealed class PositionSkillConfiguration : IEntityTypeConfiguration<PositionSkill>
{
    public void Configure(EntityTypeBuilder<PositionSkill> builder)
    {
        builder.ToTable("position_skills");

        builder.HasKey(row => row.Id);

        builder.Property(row => row.Minimum).HasConversion<string>().HasMaxLength(20);

        builder.HasOne<Skill>()
            .WithMany()
            .HasForeignKey(row => row.SkillId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(row => new { row.TenantId, row.PositionId, row.SkillId }).IsUnique();
    }
}
