using System.Reflection;
using Motee.Application.Branches;

namespace Motee.Tests.Api;

// Every refusal the figures endpoint can produce has to say which one it was.
//
// The same guard BranchReportRefusalMappingTests holds, for the same reason: the gap is
// always a missing switch arm, and a caller told only "those figures could not be worked
// out" has a request of two lists and no idea which one is wrong.
//
// Worth holding here even though the callers are developers rather than a form. A wrong
// period or an unreachable branch is exactly the mistake somebody makes while wiring the
// endpoint up, and it is the message that tells them which.
public class BranchFigureRefusalMappingTests
{
    [Fact]
    public void EveryRefusalIsNamed()
    {
        List<string> unnamed =
        [
            .. Enum.GetValues<BranchFigureRefusal>()
                .Where(refusal => refusal != BranchFigureRefusal.None)
                .Where(refusal => Message(refusal) == Fallback)
                .Select(refusal => refusal.ToString()),
        ];

        Assert.True(
            unnamed.Count == 0,
            "These refusals fall through to a generic message, so the caller is told "
            + "nothing about what to change: " + string.Join(", ", unnamed));
    }

    // The caps belong in the message. "Too many periods" leaves somebody guessing at the
    // limit, and the number is already a constant this can read.
    [Fact]
    public void TheCapsAreQuotedRatherThanDescribed()
    {
        Assert.Contains(
            BranchFigureLimits.MostRanges.ToString(),
            Message(BranchFigureRefusal.TooManyRanges),
            StringComparison.Ordinal);

        Assert.Contains(
            BranchFigureLimits.LongestRangeDays.ToString(),
            Message(BranchFigureRefusal.RangeTooLong),
            StringComparison.Ordinal);
    }

    // A branch outside the caller's reach is the only "not there" answer here. Everything
    // else is a request that was understood and refused, and a 404 on a backwards date
    // range would have somebody hunting for a branch that exists.
    [Theory]
    [InlineData(BranchFigureRefusal.UnknownBranch, "404")]
    [InlineData(BranchFigureRefusal.NoRanges, "400")]
    [InlineData(BranchFigureRefusal.TooManyRanges, "400")]
    [InlineData(BranchFigureRefusal.RangeEndsBeforeItStarts, "400")]
    [InlineData(BranchFigureRefusal.RangeTooLong, "400")]
    public void TheStatusSaysWhetherSomethingIsMissingOrRefused(
        BranchFigureRefusal refusal,
        string expected)
    {
        Assert.Contains(
            expected,
            (string)Mapper("StatusFor", typeof(BranchFigureRefusal)).Invoke(null, [refusal])!,
            StringComparison.Ordinal);
    }

    // An unreachable branch is reported as unknown rather than as forbidden, on purpose:
    // "you may not see that branch" confirms it exists, which is a thing the caller was
    // not entitled to learn.
    [Fact]
    public void AnUnreachableBranchIsNotDistinguishedFromAMissingOne()
    {
        Assert.DoesNotContain(
            "permission",
            Message(BranchFigureRefusal.UnknownBranch),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string Fallback => Message(BranchFigureRefusal.None);

    private static string Message(BranchFigureRefusal refusal) =>
        (string)Mapper("MessageFor", typeof(BranchFigureRefusal)).Invoke(null, [refusal])!;

    private static MethodInfo Mapper(string name, params Type[] parameters)
    {
        Type controller = typeof(Motee.Api.Contracts.ApiControllerBase).Assembly
            .GetType("Motee.Api.Controllers.BranchPerformanceController")!;

        return controller.GetMethod(
            name,
            BindingFlags.NonPublic | BindingFlags.Static,
            binder: null,
            parameters,
            modifiers: null)!;
    }
}
