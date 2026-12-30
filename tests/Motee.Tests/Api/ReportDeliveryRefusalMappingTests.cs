using System.Reflection;
using Motee.Application.Reports;
using Motee.Domain.Reports;

namespace Motee.Tests.Api;

// Every refusal a schedule can produce has to say which one it was.
//
// The same guard VacancyOutcomeMappingTests holds, over the Report Studio's schedule
// panel, and added after a refusal was: RecipientNotInPost arrived with B23 and would
// otherwise have come back as "Could not schedule the report." with a 400. The service
// knows exactly which person is the problem and names them in recipientEmployeeId, so
// falling through to the generic message throws away the only fact that lets somebody
// fix it.
//
// Reflection rather than a request per refusal: the gap is a missing switch arm, and
// that is visible without a database. A new member of the enum fails this test until
// somebody decides what it says.
public class ReportDeliveryRefusalMappingTests
{
    [Fact]
    public void EveryRefusalHasItsOwnMessage()
    {
        MethodInfo message = Mapper("DeliveryMessageFor");

        string fallback = Invoke(message, ReportDeliveryRefusal.None);

        List<string> unnamed =
        [
            .. Enum.GetValues<ReportDeliveryRefusal>()
                .Where(refusal => refusal != ReportDeliveryRefusal.None)
                .Where(refusal => Invoke(message, refusal) == fallback)
                .Select(refusal => refusal.ToString()),
        ];

        Assert.True(
            unnamed.Count == 0,
            "These refusals fall through to the generic message, so the panel is told "
            + "nothing about what to do differently: " + string.Join(", ", unnamed));
    }

    // Which of the two kinds of "not found" this is, because the panel treats them
    // differently: a missing report is gone, a missing person is a row to take off the
    // list. Everything else is a 400 — the request was understood and refused.
    [Theory]
    [InlineData(ReportDeliveryRefusal.SavedReportNotFound, "404")]
    [InlineData(ReportDeliveryRefusal.UnknownRecipient, "404")]
    [InlineData(ReportDeliveryRefusal.RecipientNotInPost, "400")]
    [InlineData(ReportDeliveryRefusal.RecipientHasNoAccount, "400")]
    [InlineData(ReportDeliveryRefusal.ReportArchived, "400")]
    public void TheStatusSaysWhetherSomethingIsMissingOrRefused(
        ReportDeliveryRefusal refusal,
        string expected)
    {
        Assert.Contains(
            expected,
            Invoke(Mapper("DeliveryStatusFor"), refusal),
            StringComparison.Ordinal);
    }

    // The two refusals about one person have to distinguish between them, or the panel
    // cannot say whether to wait for somebody's start date or to take them off the list.
    [Fact]
    public void NotStartedAndNoAccountReadDifferently()
    {
        MethodInfo message = Mapper("DeliveryMessageFor");

        Assert.NotEqual(
            Invoke(message, ReportDeliveryRefusal.RecipientNotInPost),
            Invoke(message, ReportDeliveryRefusal.RecipientHasNoAccount));
    }

    private static MethodInfo Mapper(string name)
    {
        Type controller = typeof(Motee.Api.Contracts.ApiControllerBase).Assembly
            .GetType("Motee.Api.Controllers.ReportsController")!;

        return controller.GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.Name == name
                && method.GetParameters()[0].ParameterType == typeof(ReportDeliveryResult));
    }

    private static string Invoke(MethodInfo method, ReportDeliveryRefusal refusal) =>
        (string)method.Invoke(null, [ReportDeliveryResult.Failed(refusal)])!;
}
