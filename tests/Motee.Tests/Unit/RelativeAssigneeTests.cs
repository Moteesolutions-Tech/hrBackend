using Motee.Domain.Workflows;

namespace Motee.Tests.Unit;

// A task can name the person the run is about, rather than only a function or a fixed
// individual. The old engine could not: the Employee access level resolved to an
// arbitrary employee in post, and a joiner is Pending, so a workflow could never say
// "the joiner does this".
public class RelativeAssigneeTests
{
    private static readonly Guid Joiner = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Manager = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Head = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Fact]
    public void TheJoinerDoesTheirOwnTask()
    {
        (Guid? who, string? reason) = RelativeAssignee.Resolve(
            AssigneeKind.Subject, Joiner, Manager, Head);

        Assert.Equal(Joiner, who);
        Assert.Null(reason);
    }

    [Fact]
    public void TheirManagerDoesTheirManagersTask()
    {
        (Guid? who, string? reason) = RelativeAssignee.Resolve(
            AssigneeKind.SubjectLineManager, Joiner, Manager, Head);

        Assert.Equal(Manager, who);
        Assert.Null(reason);
    }

    [Fact]
    public void TheirDepartmentHeadDoesTheHeadsTask()
    {
        (Guid? who, string? reason) = RelativeAssignee.Resolve(
            AssigneeKind.SubjectDepartmentHead, Joiner, Manager, Head);

        Assert.Equal(Head, who);
        Assert.Null(reason);
    }

    // The case the whole thing turns on. Falling back to a holder of some access level
    // is what it used to do, and it is how a joiner's reference check ended up with
    // somebody in another department who had no idea why.
    [Fact]
    public void WithNoManagerRecordedNobodyGetsItAndItSaysWhy()
    {
        (Guid? who, string? reason) = RelativeAssignee.Resolve(
            AssigneeKind.SubjectLineManager, Joiner, managerId: null, departmentHeadId: Head);

        Assert.Null(who);
        Assert.Equal("No line manager is recorded for this employee.", reason);
    }

    [Fact]
    public void WithNoDepartmentHeadRecordedNobodyGetsItEither()
    {
        (Guid? who, string? reason) = RelativeAssignee.Resolve(
            AssigneeKind.SubjectDepartmentHead, Joiner, Manager, departmentHeadId: null);

        Assert.Null(who);
        Assert.Equal("No head is recorded for this department.", reason);
    }

    // Checking your own work is not a check. The approval engine refuses the same
    // shape for the same reason.
    [Fact]
    public void SomebodyRecordedAsTheirOwnManagerDoesNotGetTheirManagersTask()
    {
        (Guid? who, string? reason) = RelativeAssignee.Resolve(
            AssigneeKind.SubjectLineManager, Joiner, managerId: Joiner, departmentHeadId: Head);

        Assert.Null(who);
        Assert.Equal("This employee is recorded as their own manager.", reason);
    }

    [Fact]
    public void SomebodyWhoHeadsTheirOwnDepartmentDoesNotGetTheHeadsTask()
    {
        (Guid? who, string? reason) = RelativeAssignee.Resolve(
            AssigneeKind.SubjectDepartmentHead, Joiner, Manager, departmentHeadId: Joiner);

        Assert.Null(who);
        Assert.Equal("This employee heads their own department.", reason);
    }

    // A run about a vacancy has no person at its centre. Not an error in the workflow:
    // the same workflow run for a joiner resolves perfectly well.
    [Fact]
    public void ARunAboutNobodyLeavesTheTaskUnassigned()
    {
        (Guid? who, string? reason) = RelativeAssignee.Resolve(
            AssigneeKind.Subject, subjectEmployeeId: null, managerId: null, departmentHeadId: null);

        Assert.Null(who);
        Assert.Equal("This run is not about a person.", reason);
    }

    [Theory]
    [InlineData(AssigneeKind.AccessLevel)]
    [InlineData(AssigneeKind.Employee)]
    public void TheFixedKindsAreLeftToTheCaller(AssigneeKind kind)
    {
        (Guid? who, string? reason) = RelativeAssignee.Resolve(kind, Joiner, Manager, Head);

        Assert.Null(who);
        Assert.Null(reason);
        Assert.False(RelativeAssignee.IsRelative(kind));
    }

    // A reviewer is offered the same choices less Subject, so the two enums have to
    // line up where they overlap.
    [Theory]
    [InlineData(ReviewerKind.AccessLevel, AssigneeKind.AccessLevel)]
    [InlineData(ReviewerKind.Employee, AssigneeKind.Employee)]
    [InlineData(ReviewerKind.SubjectLineManager, AssigneeKind.SubjectLineManager)]
    [InlineData(ReviewerKind.SubjectDepartmentHead, AssigneeKind.SubjectDepartmentHead)]
    public void AReviewerKindMeansTheSameAsTheAssigneeKindItMirrors(
        ReviewerKind reviewer,
        AssigneeKind assignee)
    {
        Assert.Equal(assignee, RelativeAssignee.AsAssignee(reviewer));
        Assert.Equal(
            RelativeAssignee.IsRelative(assignee), RelativeAssignee.IsRelative(reviewer));
    }
}

// What the builder is allowed to save. A relative task names nobody, which used to be
// the one thing a task could not do.
public class RelativeAssigneeValidationTests
{
    private static WorkflowTask Task(AssigneeKind kind) => new()
    {
        Title = "Fill in your starter form",
        AssigneeKind = kind,
    };

    [Theory]
    [InlineData(AssigneeKind.Subject)]
    [InlineData(AssigneeKind.SubjectLineManager)]
    [InlineData(AssigneeKind.SubjectDepartmentHead)]
    public void ARelativeTaskNeedsNoAccessLevelOrEmployee(AssigneeKind kind) =>
        Assert.Equal(WorkflowRefusal.None, WorkflowRules.TaskRefusal(Task(kind)));

    [Theory]
    [InlineData(AssigneeKind.AccessLevel)]
    [InlineData(AssigneeKind.Employee)]
    public void TheFixedKindsStillNeedSomebody(AssigneeKind kind) =>
        Assert.Equal(
            WorkflowRefusal.AssigneeRequired, WorkflowRules.TaskRefusal(Task(kind)));

    [Fact]
    public void ARelativeReviewerNeedsNoAccessLevel()
    {
        WorkflowTask task = Task(AssigneeKind.Subject);
        task.HasReviewer = true;
        task.ReviewerKind = ReviewerKind.SubjectLineManager;

        Assert.Equal(WorkflowRefusal.None, WorkflowRules.TaskRefusal(task));
    }

    // The toggle on with nobody behind it leaves work that can be handed in and never
    // signed off.
    [Theory]
    [InlineData(ReviewerKind.AccessLevel)]
    [InlineData(ReviewerKind.Employee)]
    public void AFixedReviewerStillNeedsSomebody(ReviewerKind kind)
    {
        WorkflowTask task = Task(AssigneeKind.Subject);
        task.HasReviewer = true;
        task.ReviewerKind = kind;

        Assert.Equal(WorkflowRefusal.ReviewerRequired, WorkflowRules.TaskRefusal(task));
    }
}
