using System.Reflection;
using Motee.Domain.Branches;

namespace Motee.Tests.Api;

// Every refusal a branch report can produce has to say which one it was.
//
// The same guard ReportDeliveryRefusalMappingTests and VacancyOutcomeMappingTests hold,
// and for the same reason: the gap is always a missing switch arm, and a refusal that
// falls through to "That scheduled report could not be saved." tells somebody staring at
// a form of eight fields nothing at all about which one to change.
//
// Two mappers rather than one, because the refusals come from two screens. A target out
// of range belongs to the targets panel and names the indicator; an invalid address
// belongs to the schedule panel and names the row. A refusal has to be named by one of
// the two — being named by both is not required and neither is being named by the right
// one, which is a judgement no reflection test can make.
//
// Reflection rather than a request per refusal: this needs no database, so it runs in
// milliseconds and a new member of the enum fails until somebody decides what it says.
public class BranchReportRefusalMappingTests
{
    [Fact]
    public void EveryRefusalIsNamedBySomething()
    {
        List<string> unnamed =
        [
            .. Enum.GetValues<BranchReportRefusal>()
                .Where(refusal => refusal != BranchReportRefusal.None)
                .Where(refusal => !Named(refusal))
                .Select(refusal => refusal.ToString()),
        ];

        Assert.True(
            unnamed.Count == 0,
            "These refusals fall through to a generic message on both mappers, so the "
            + "screen is told nothing about what to change: " + string.Join(", ", unnamed));
    }

    // The schedule refusals are the schedule panel's, and the two settings refusals are
    // the targets panel's. Asserted by name rather than left to the test above, which
    // would be satisfied by the wrong mapper happening to name one.
    [Theory]
    [InlineData(BranchReportRefusal.NameRequired)]
    [InlineData(BranchReportRefusal.NameTooLong)]
    [InlineData(BranchReportRefusal.NoKpis)]
    [InlineData(BranchReportRefusal.UnknownKpi)]
    [InlineData(BranchReportRefusal.NoRecipients)]
    [InlineData(BranchReportRefusal.TooManyRecipients)]
    [InlineData(BranchReportRefusal.RecipientNeedsAnAddress)]
    [InlineData(BranchReportRefusal.RecipientAddressInvalid)]
    [InlineData(BranchReportRefusal.UnknownRecipient)]
    [InlineData(BranchReportRefusal.UnknownBranch)]
    [InlineData(BranchReportRefusal.ScheduleNotFound)]
    public void TheSchedulePanelsRefusalsReadFromTheSchedulePanel(BranchReportRefusal refusal)
    {
        Assert.NotEqual(ScheduleFallback, ScheduleMessage(refusal));
    }

    [Theory]
    [InlineData(BranchReportRefusal.TargetOutOfRange)]
    [InlineData(BranchReportRefusal.NoScoreKpis)]
    public void TheTargetsPanelsRefusalsReadFromTheTargetsPanel(BranchReportRefusal refusal)
    {
        Assert.NotEqual(TargetFallback, TargetMessage(refusal, BranchKpi.Attendance));
    }

    // Only one of these is "gone". Everything else is a request that was understood and
    // refused, and a 404 on a bad email address would have the panel telling somebody the
    // schedule does not exist.
    [Theory]
    [InlineData(BranchReportRefusal.ScheduleNotFound, "404")]
    [InlineData(BranchReportRefusal.UnknownRecipient, "400")]
    [InlineData(BranchReportRefusal.UnknownBranch, "400")]
    [InlineData(BranchReportRefusal.RecipientAddressInvalid, "400")]
    [InlineData(BranchReportRefusal.TargetOutOfRange, "400")]
    [InlineData(BranchReportRefusal.NoScoreKpis, "400")]
    public void TheStatusSaysWhetherSomethingIsMissingOrRefused(
        BranchReportRefusal refusal,
        string expected)
    {
        Assert.Contains(
            expected,
            (string)Mapper("StatusFor", typeof(BranchReportRefusal))
                .Invoke(null, [refusal])!,
            StringComparison.Ordinal);
    }

    // Naming the indicator is the whole usefulness of the message: "a target is out of
    // range" leaves ten to check, and a company that has just typed one figure knows
    // exactly which one it typed.
    [Fact]
    public void AnOutOfRangeTargetNamesTheIndicator()
    {
        string named = TargetMessage(BranchReportRefusal.TargetOutOfRange, BranchKpi.Rating);
        string unnamed = TargetMessage(BranchReportRefusal.TargetOutOfRange, null);

        Assert.Contains("rating", named, StringComparison.Ordinal);
        Assert.NotEqual(named, unnamed);
    }

    // A new indicator added to the enum falls into the Rating arm and is described as
    // "branch rating", which would be wrong in a message somebody is meant to act on.
    [Fact]
    public void EveryIndicatorHasItsOwnWording()
    {
        MethodInfo describe = Mapper("Describe", typeof(BranchKpi));

        List<string> wordings =
        [
            .. Enum.GetValues<BranchKpi>()
                .Select(kpi => (string)describe.Invoke(null, [kpi])!),
        ];

        Assert.Equal(wordings.Count, wordings.Distinct(StringComparer.Ordinal).Count());
    }

    private static string ScheduleFallback =>
        ScheduleMessage(BranchReportRefusal.None);

    private static string TargetFallback =>
        TargetMessage(BranchReportRefusal.None, null);

    private static bool Named(BranchReportRefusal refusal) =>
        ScheduleMessage(refusal) != ScheduleFallback
        || TargetMessage(refusal, BranchKpi.Attendance) != TargetFallback;

    private static string ScheduleMessage(BranchReportRefusal refusal) =>
        (string)Mapper("MessageFor", typeof(BranchReportRefusal), typeof(string))
            .Invoke(null, [refusal, null])!;

    private static string TargetMessage(BranchReportRefusal refusal, BranchKpi? offending) =>
        (string)Mapper("MessageFor", typeof(BranchReportRefusal), typeof(BranchKpi?))
            .Invoke(null, [refusal, offending])!;

    private static MethodInfo Mapper(string name, params Type[] parameters)
    {
        Type controller = typeof(Motee.Api.Contracts.ApiControllerBase).Assembly
            .GetType("Motee.Api.Controllers.BranchPerformanceController")!;

        return controller.GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.Name == name
                && method.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters));
    }
}
