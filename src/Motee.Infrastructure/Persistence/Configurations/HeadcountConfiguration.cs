using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Motee.Domain.Headcount;

namespace Motee.Infrastructure.Persistence.Configurations;

internal sealed class HeadcountPlanConfiguration : IEntityTypeConfiguration<HeadcountPlan>
{
    public void Configure(EntityTypeBuilder<HeadcountPlan> builder)
    {
        builder.ToTable("headcount_plans");

        builder.HasKey(plan => plan.Id);

        builder.Property(plan => plan.Period).HasMaxLength(10).IsRequired();

        builder.Property(plan => plan.Budget).HasPrecision(18, 4);

        // One target per department per period. Two is two answers to one
        // question, and nothing downstream could choose between them.
        builder
            .HasIndex(plan => new { plan.DepartmentId, plan.Period })
            .IsUnique()
            .HasDatabaseName("ix_headcount_plans_one_per_period");

        // The board reads a whole period at a time.
        builder.HasIndex(plan => new { plan.TenantId, plan.Period });
    }
}

internal sealed class HeadcountScenarioConfiguration : IEntityTypeConfiguration<HeadcountScenario>
{
    public void Configure(EntityTypeBuilder<HeadcountScenario> builder)
    {
        builder.ToTable("headcount_scenarios");

        builder.HasKey(scenario => scenario.Id);

        builder.Property(scenario => scenario.Name).HasMaxLength(200).IsRequired();

        builder.Property(scenario => scenario.Description).HasMaxLength(2000);

        builder.Property(scenario => scenario.BasePeriod).HasMaxLength(10).IsRequired();

        // Read with the scenario, replaced with it, never filtered on in SQL.
        RecruitmentJson.AsJsonb<HeadcountScenario, ScenarioAdjustment>(
            builder.Property(scenario => scenario.Adjustments));

        // The screen lists a company's scenarios newest first.
        builder.HasIndex(scenario => new { scenario.TenantId, scenario.CreatedAt });
    }
}
