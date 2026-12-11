using System.Reflection;
using Motee.Application.Employees;

namespace Motee.Tests.Api;

// Every refusal the join endpoint can produce has to say which one it was.
//
// WrongPassword was added to the service and never mapped in the controller, so it fell
// through to "Could not complete your onboarding." with a 400 — which is what somebody
// joining a second company saw when they typed the wrong password for the account they
// already had. The API knew exactly what was wrong and the person was told nothing. The
// message is the whole product at that moment: there is no second screen to explain it.
//
// Reflection rather than a request per outcome, because the gap is a missing switch arm
// and that is visible without a database. A new member of the enum fails this test until
// somebody decides what it says.
public class JoinOutcomeMappingTests
{
    [Fact]
    public void EveryRefusalHasItsOwnMessage()
    {
        MethodInfo message = Mapper("MessageFor");

        string fallback = Invoke<string>(message, AcceptInviteOutcome.Succeeded);

        List<string> unnamed =
        [
            .. Enum.GetValues<AcceptInviteOutcome>()
                .Where(outcome => outcome != AcceptInviteOutcome.Succeeded)
                .Where(outcome => Invoke<string>(message, outcome) == fallback)
                .Select(outcome => outcome.ToString()),
        ];

        Assert.True(
            unnamed.Count == 0,
            "These outcomes fall through to the generic message, so the caller is told "
            + "nothing about what to do differently: " + string.Join(", ", unnamed));
    }

    // The status matters as much as the words: a 400 reads as "your form is malformed"
    // to every client, and a wrong password is not that.
    [Fact]
    public void ARefusedPasswordIsAnAuthenticationFailure()
    {
        Assert.Equal(
            "401",
            Invoke<string>(Mapper("StatusFor"), AcceptInviteOutcome.WrongPassword));
    }

    private static MethodInfo Mapper(string name)
    {
        Type controller = typeof(Motee.Api.Contracts.ApiControllerBase).Assembly
            .GetType("Motee.Api.Controllers.JoinController")!;

        return controller.GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.Name == name
                && method.GetParameters()[0].ParameterType == typeof(AcceptInviteOutcome));
    }

    private static T Invoke<T>(MethodInfo method, AcceptInviteOutcome outcome) =>
        (T)method.Invoke(null, [outcome])!;
}
