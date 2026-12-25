using Motee.Domain.Workflows;

namespace Motee.Tests.Workflows;

// Which workflow a lifecycle event runs, when a company has written more than one.
//
// Nothing selected before this, because nothing started runs: every workflow in the
// product was started by hand, against a workflow id the person had just clicked. So a
// company that added "Engineering onboarding" alongside the standard one had no way for
// the product to decide which applied, and the question had never been asked.
//
// Written before the rule.
public class WorkflowSelectionTests
{
    private static readonly DateOnly Today = new(2026, 6, 15);

    private static readonly Guid Engineering = Guid.NewGuid();
    private static readonly Guid Sales = Guid.NewGuid();

    private static Workflow Of(
        string title,
        WorkflowTriggerEvent? on = WorkflowTriggerEvent.OnboardingInitiated,
        Guid? department = null,
        string? employmentType = null,
        WorkflowStatus status = WorkflowStatus.Active,
        WorkflowTriggerMode mode = WorkflowTriggerMode.Automatic,
        DateOnly? effectiveFrom = null) => new()
        {
            Id = Guid.NewGuid(),
            Title = title,
            TriggerMode = mode,
            ScheduleKind = ScheduleKind.Relative,
            TriggerEvent = on,
            OffsetValue = 0,
            OffsetUnit = ScheduleOffsetUnit.Days,
            ScopeKind = department is null ? WorkflowScopeKind.All : WorkflowScopeKind.Department,
            ScopeDepartmentId = department,
            EmploymentType = employmentType,
            Status = status,
            EffectiveFrom = effectiveFrom,
        };

    private static Workflow? Pick(
        IReadOnlyList<Workflow> from,
        Guid? department = null,
        string? employmentType = null,
        WorkflowTriggerEvent on = WorkflowTriggerEvent.OnboardingInitiated) =>
        WorkflowSelection.Best(
            from,
            on,
            department,
            employmentType is null ? [] : [employmentType],
            Today);

    // ── the four tiers ──────────────────────────────────────────────────────

    [Fact]
    public void TheCompanyWideWorkflowRunsWhenItIsTheOnlyOne()
    {
        Workflow standard = Of("Standard Onboarding");

        Assert.Equal(standard, Pick([standard], Engineering, "Permanent"));
    }

    [Fact]
    public void ADepartmentsOwnWorkflowBeatsTheCompanyWideOne()
    {
        Workflow standard = Of("Standard Onboarding");
        Workflow engineering = Of("Engineering Onboarding", department: Engineering);

        Assert.Equal(engineering, Pick([standard, engineering], Engineering, "Permanent"));
    }

    [Fact]
    public void AnEmploymentTypesWorkflowBeatsTheCompanyWideOne()
    {
        Workflow standard = Of("Standard Onboarding");
        Workflow contractors = Of("Contractor Onboarding", employmentType: "Contract");

        Assert.Equal(contractors, Pick([standard, contractors], Engineering, "Contract"));
    }

    // The acceptance criterion, in order: an Engineering permanent hire takes the
    // Engineering-permanent workflow, then Engineering, then the standard one.
    [Fact]
    public void BothTogetherBeatEither()
    {
        Workflow standard = Of("Standard Onboarding");
        Workflow engineering = Of("Engineering Onboarding", department: Engineering);
        Workflow permanent = Of("Permanent Onboarding", employmentType: "Permanent");
        Workflow both = Of(
            "Engineering Permanent", department: Engineering, employmentType: "Permanent");

        Assert.Equal(
            both,
            Pick([standard, engineering, permanent, both], Engineering, "Permanent"));
    }

    [Fact]
    public void ADepartmentMatchBeatsAnEmploymentTypeMatch()
    {
        Workflow engineering = Of("Engineering Onboarding", department: Engineering);
        Workflow permanent = Of("Permanent Onboarding", employmentType: "Permanent");

        Assert.Equal(engineering, Pick([engineering, permanent], Engineering, "Permanent"));
    }

    // ── what does not apply at all ──────────────────────────────────────────

    // The distinction the tiers do not make on their own. Another department's
    // workflow is not a less specific match that could be settled for — it is the
    // wrong workflow, and a Sales hire must not run Engineering's checklist because
    // Engineering's is the only one written.
    [Fact]
    public void AnotherDepartmentsWorkflowIsNotSettledFor()
    {
        Workflow engineering = Of("Engineering Onboarding", department: Engineering);

        Assert.Null(Pick([engineering], Sales, "Permanent"));
    }

    [Fact]
    public void AnotherEmploymentTypesWorkflowIsNotSettledFor()
    {
        Workflow contractors = Of("Contractor Onboarding", employmentType: "Contract");

        Assert.Null(Pick([contractors], Engineering, "Permanent"));
    }

    // A hire with no department recorded cannot match a department-scoped workflow —
    // but the company-wide one still applies, which is what stops an incomplete
    // record from silently getting no onboarding at all.
    [Fact]
    public void AHireWithNoDepartmentFallsToTheCompanyWideWorkflow()
    {
        Workflow standard = Of("Standard Onboarding");
        Workflow engineering = Of("Engineering Onboarding", department: Engineering);

        Assert.Equal(standard, Pick([standard, engineering], department: null));
    }

    [Fact]
    public void AWorkflowForAnotherEventIsNotConsidered()
    {
        Workflow offboarding = Of(
            "Standard Offboarding", on: WorkflowTriggerEvent.OffboardingInitiated);

        Assert.Null(Pick([offboarding]));
    }

    [Fact]
    public void ADraftWorkflowDoesNotRun()
    {
        Workflow draft = Of("Standard Onboarding", status: WorkflowStatus.Draft);

        Assert.Null(Pick([draft]));
    }

    [Fact]
    public void AnArchivedWorkflowDoesNotRun()
    {
        Workflow archived = Of("Standard Onboarding", status: WorkflowStatus.Archived);

        Assert.Null(Pick([archived]));
    }

    // Written for next quarter. IsRunnable already says so; selection has to ask it,
    // or a version dated ahead would be chosen and then refused at the point of
    // starting — which reads to everybody as "onboarding is broken".
    [Fact]
    public void AVersionThatHasNotTakenEffectIsNotChosen()
    {
        Workflow standard = Of("Standard Onboarding");
        Workflow nextQuarter = Of(
            "Engineering Onboarding",
            department: Engineering,
            effectiveFrom: Today.AddMonths(3));

        Assert.Equal(standard, Pick([standard, nextQuarter], Engineering));
    }

    // A workflow somebody starts by hand is not an answer to an event. The whole
    // point of the trigger mode is that one of these waits to be clicked.
    [Fact]
    public void AManualWorkflowIsNotStartedByAnEvent()
    {
        Workflow manual = Of("Standard Onboarding", mode: WorkflowTriggerMode.Manual);

        Assert.Null(Pick([manual]));
    }

    // ── ties ────────────────────────────────────────────────────────────────

    // Two at the same level is a configuration a company can reach, so it needs an
    // answer rather than whichever row the database hands back first — the same hire
    // on two days would otherwise run two different checklists.
    [Fact]
    public void TheMostRecentlyEffectiveWinsATie()
    {
        Workflow older = Of(
            "Engineering Onboarding",
            department: Engineering,
            effectiveFrom: Today.AddMonths(-6));

        Workflow newer = Of(
            "Engineering Onboarding v2",
            department: Engineering,
            effectiveFrom: Today.AddDays(-1));

        Assert.Equal(newer, Pick([older, newer], Engineering));
        Assert.Equal(newer, Pick([newer, older], Engineering));
    }

    // Null means "from the beginning", so it loses to anything with a date on it.
    [Fact]
    public void AWorkflowWithNoEffectiveDateIsTheOlderOne()
    {
        Workflow always = Of("Engineering Onboarding", department: Engineering);
        Workflow dated = Of(
            "Engineering Onboarding v2",
            department: Engineering,
            effectiveFrom: Today.AddDays(-1));

        Assert.Equal(dated, Pick([always, dated], Engineering));
    }

    // ── matching the type itself ────────────────────────────────────────────

    [Fact]
    public void EmploymentTypeIsMatchedWithoutRegardToCaseOrSpacing()
    {
        Workflow contractors = Of("Contractor Onboarding", employmentType: " contract ");

        Assert.Equal(contractors, Pick([contractors], employmentType: "Contract"));
    }

    // The reason the subject brings a list rather than one string.
    //
    // The workflow builder's dropdown stores the configured type's id, while an
    // employee carries the built-in kind, and a company may have renamed the type on
    // top of that. All three name the same employment, and a comparison that knew only
    // one of them would have left every employment-type workflow quietly inert.
    [Fact]
    public void AnyOfTheNamesTheSubjectsEmploymentGoesByCounts()
    {
        Guid configured = Guid.NewGuid();

        Workflow byId = Of("Contractor Onboarding", employmentType: configured.ToString());
        Workflow byName = Of("Contractor Onboarding", employmentType: "Contract staff");

        IReadOnlyCollection<string> names = ["Contract", configured.ToString(), "Contract staff"];

        Assert.Equal(
            byId,
            WorkflowSelection.Best(
                [byId], WorkflowTriggerEvent.OnboardingInitiated, null, names, Today));

        Assert.Equal(
            byName,
            WorkflowSelection.Best(
                [byName], WorkflowTriggerEvent.OnboardingInitiated, null, names, Today));
    }

    // Hyphens and underscores are how three screens spell one answer.
    [Theory]
    [InlineData("Full-time")]
    [InlineData("full_time")]
    [InlineData("FULLTIME")]
    public void SeparatorsAndCaseDoNotChangeTheAnswer(string written)
    {
        Workflow workflow = Of("Full-time Onboarding", employmentType: written);

        Assert.Equal(
            workflow,
            WorkflowSelection.Best(
                [workflow],
                WorkflowTriggerEvent.OnboardingInitiated,
                null,
                ["FullTime"],
                Today));
    }

    [Fact]
    public void AHireWithNoEmploymentTypeFallsToTheCompanyWideWorkflow()
    {
        Workflow standard = Of("Standard Onboarding");
        Workflow contractors = Of("Contractor Onboarding", employmentType: "Contract");

        Assert.Equal(standard, Pick([standard, contractors], employmentType: null));
    }

    [Fact]
    public void NothingIsChosenFromAnEmptyList()
    {
        Assert.Null(Pick([]));
    }
}
