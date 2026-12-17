using System.Reflection;
using Motee.Application.Recruitment;

namespace Motee.Tests.Api;

// Every refusal a vacancy can produce has to say which one it was.
//
// The same guard JoinOutcomeMappingTests holds over the join endpoint, over the
// vacancy's, because the same thing happened: three outcomes were added to the service
// for the role-definition stage and the controller's switch did not know them, so all
// three would have come back as "Could not save the vacancy." with a 400. The service
// knew exactly which rule was broken and the caller would have been told nothing.
//
// It matters more here than the count of outcomes suggests. Two of the three are
// refusals about a contradiction between two fields — a length on a permanent post, a
// template with no template — and the only way anybody fixes one is being told which
// field to change.
//
// Reflection rather than a request per outcome: the gap is a missing switch arm, and
// that is visible without a database. A new member of the enum fails this test until
// somebody decides what it says.
public class VacancyOutcomeMappingTests
{
    [Fact]
    public void EveryRefusalHasItsOwnMessage()
    {
        MethodInfo message = Mapper("MessageFor");

        string fallback = Invoke(message, VacancyOutcome.Succeeded);

        List<string> unnamed =
        [
            .. Enum.GetValues<VacancyOutcome>()
                .Where(outcome => outcome != VacancyOutcome.Succeeded)
                .Where(outcome => Invoke(message, outcome) == fallback)
                .Select(outcome => outcome.ToString()),
        ];

        Assert.True(
            unnamed.Count == 0,
            "These outcomes fall through to the generic message, so the caller is told "
            + "nothing about what to do differently: " + string.Join(", ", unnamed));
    }

    // A refusal about two fields disagreeing has to name both sides, or the message
    // sends somebody to change the wrong one. "Only a fixed-term post has a length"
    // leaves them editing the months when the employment type may be what is wrong.
    [Theory]
    [InlineData(VacancyOutcome.DurationNotFixedTerm, "employment type")]
    [InlineData(VacancyOutcome.JobDescriptionSourceMismatch, "job description")]
    public void AContradictionNamesBothFields(VacancyOutcome outcome, string expected)
    {
        Assert.Contains(
            expected,
            Invoke(Mapper("MessageFor"), outcome),
            StringComparison.OrdinalIgnoreCase);
    }

    private static MethodInfo Mapper(string name)
    {
        Type controller = typeof(Motee.Api.Contracts.ApiControllerBase).Assembly
            .GetType("Motee.Api.Controllers.VacanciesController")!;

        return controller.GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.Name == name
                && method.GetParameters()[0].ParameterType == typeof(VacancyOutcome));
    }

    private static string Invoke(MethodInfo method, VacancyOutcome outcome) =>
        (string)method.Invoke(null, [outcome])!;
}
