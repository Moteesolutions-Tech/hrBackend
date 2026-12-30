using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Controllers;
using Motee.Domain.Authorization;

namespace Motee.Tests.Authorization;

// Every write to a company-wide setting needs a grant that reaches the whole company.
//
// Reported as B19, and the same shape as the read gate beside this file. A route says
// which module and which action it needs; it never said how far the caller has to reach.
// The seeded Line Manager level holds Edit on the attendance and sickness modules over
// their direct reports — a scope that means nothing to a setting with no employee
// attached — so a manager could rewrite the Bradford bands, the trigger days, the
// lateness deductions, the presence checks and the company's working-hours patterns for
// everybody, from screens meant to show them their own team.
//
// Three of those were in the report. Two were not: the deduction policy and the presence
// settings are the same shape and were found by sweeping for the shape rather than by
// fixing what was listed. That is the argument for this being a sweep rather than five
// assertions — the next settings endpoint should not depend on somebody remembering.
//
// The rule is mechanical: a write whose route names a settings-shaped thing must declare
// MinimumScope = All, or appear below with the reason it is not company-wide.
public class CompanyWideWriteGateTests
{
    // Writes that look company-wide by their route and are not, each with the reason.
    // Keyed "Controller.Action".
    private static readonly Dictionary<string, string> NotCompanyWide =
        new(StringComparer.Ordinal)
        {
            // One person's working preferences on their own record — the route takes an
            // employeeId and the service narrows by the caller's viewer, so this is a
            // write to somebody rather than to the company. It is "preferences" by name
            // only, which is exactly why the sweep catches it and the list excuses it.
            ["EmployeeProfileRecordsController.SavePreferences"] =
                "One employee's own preferences, narrowed by Viewer in "
                + "EmployeeProfileRecordService.SavePreferencesAsync.",
        };

    [Fact]
    public void EverySettingsWriteRequiresCompanyWideReach()
    {
        string[] unclassified =
        [
            .. SettingsWrites()
                .Where(write =>
                    write.Minimum < DataScopeKind.All
                    && !NotCompanyWide.ContainsKey(write.Key))
                .Select(write => $"{write.Key}  ({write.Module})")
                .Distinct()
                .Order(),
        ];

        Assert.True(
            unclassified.Length == 0,
            "These writes change something the whole company is held to, and a grant "
            + "narrower than the whole company can reach them. Either add "
            + "MinimumScope = DataScopeKind.All to the endpoint, or add it to "
            + "NotCompanyWide with the reason it is one person's setting:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, unclassified.Select(line => "  " + line)));
    }

    // An entry for a route that has since been gated, renamed or deleted is a line
    // nobody will question later, and it would quietly excuse a future route that
    // happened to take the same name.
    [Fact]
    public void NothingInTheAllowlistIsStale()
    {
        HashSet<string> ungated =
        [
            .. SettingsWrites()
                .Where(write => write.Minimum < DataScopeKind.All)
                .Select(write => write.Key),
        ];

        string[] stale = [.. NotCompanyWide.Keys.Where(key => !ungated.Contains(key)).Order()];

        Assert.True(
            stale.Length == 0,
            "These are listed as not company-wide but no longer exist as ungated "
            + "settings writes — they have been gated, renamed or removed. Delete the "
            + "entries:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, stale.Select(line => "  " + line)));
    }

    // The sweep is only as good as its reach. If the reflection stops matching — a
    // renamed attribute, a moved controller — both tests above pass while checking
    // nothing.
    [Fact]
    public void TheSweepActuallyFindsSettingsWrites() =>
        Assert.True(
            SettingsWrites().Count >= 4,
            "The sweep found almost no settings writes, so it has stopped matching and "
            + "the gate above is checking nothing.");

    // The sickness settings specifically, because that is the one devaycon asked to have
    // fixed before it reaches develop and the sweep would not say which it covered.
    [Fact]
    public void TheSicknessSettingsWriteIsGated() =>
        Assert.Equal(
            DataScopeKind.All,
            Minimum<SicknessController>(nameof(SicknessController.SaveSettings)));

    // A work schedule is one of the company's own patterns. Editing "Night Shift"
    // changes the hours of everybody on it, whichever team they are in, so all four
    // writes to the schedule itself are company-wide — not only the two reported.
    [Theory]
    [InlineData(nameof(WorkSchedulesController.Create))]
    [InlineData(nameof(WorkSchedulesController.Update))]
    [InlineData(nameof(WorkSchedulesController.MakeDefault))]
    [InlineData(nameof(WorkSchedulesController.Delete))]
    public void EveryWriteToAScheduleItselfIsGated(string action) =>
        Assert.Equal(DataScopeKind.All, Minimum<WorkSchedulesController>(action));

    // Putting one person on an existing pattern is not a company-wide write — a manager
    // may move their own team — so it keeps Edit and is narrowed inside the service
    // instead. The floor is still above Self: which hours somebody is held to is not
    // theirs to set.
    [Fact]
    public void AssigningOnePersonIsNotCompanyWideButIsAboveSelf()
    {
        DataScopeKind minimum =
            Minimum<WorkSchedulesController>(nameof(WorkSchedulesController.Assign));

        Assert.True(minimum > DataScopeKind.Self, $"Assign requires only {minimum}.");
        Assert.True(minimum < DataScopeKind.All, $"Assign requires {minimum}, too broad.");
    }

    private static DataScopeKind Minimum<TController>(string action)
        where TController : ControllerBase
    {
        MethodInfo method = typeof(TController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Single(candidate => candidate.Name == action);

        RequiresPermissionAttribute attribute =
            method.GetCustomAttributes<RequiresPermissionAttribute>().Single();

        return attribute.MinimumScope;
    }

    // Writes whose route names a setting, a policy or a rule the company is held to.
    //
    // By route rather than by a hand-kept list of controllers, so a new settings
    // endpoint is swept in by being named like one. It misses a company-wide write
    // called something else entirely, which is why the named assertions above exist
    // beside it.
    private static IReadOnlyList<(string Key, string Module, DataScopeKind Minimum)>
        SettingsWrites()
    {
        string[] shapes = ["settings", "policy", "policies", "rules", "preferences"];

        List<(string, string, DataScopeKind)> found = [];

        foreach (Type controller in typeof(EmployeesController).Assembly
            .GetTypes()
            .Where(type => typeof(ControllerBase).IsAssignableFrom(type) && !type.IsAbstract))
        {
            foreach (MethodInfo action in controller.GetMethods(
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                string? route = WriteRoute(action);

                if (route is null
                    || !shapes.Any(shape =>
                        route.Contains(shape, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                // Method first, then the class: an action can carry its own, and a
                // controller can set one for all of them.
                RequiresPermissionAttribute? permission =
                    action.GetCustomAttributes<RequiresPermissionAttribute>().FirstOrDefault()
                    ?? controller.GetCustomAttributes<RequiresPermissionAttribute>()
                        .FirstOrDefault();

                // No permission attribute at all is a different gate's business — some
                // routes are [RequiresEmployee] or deliberately anonymous, and this
                // test would have nothing to say about them.
                if (permission is null)
                {
                    continue;
                }

                found.Add((
                    $"{controller.Name}.{action.Name}",
                    permission.Module,
                    permission.MinimumScope));
            }
        }

        return found;
    }

    // The route template of a write, or null when the action is not one. A template of
    // "" is a write to the controller's own base route, which still counts — the route
    // shape then comes from the controller.
    private static string? WriteRoute(MethodInfo action)
    {
        string? template =
            action.GetCustomAttribute<HttpPutAttribute>()?.Template
            ?? action.GetCustomAttribute<HttpPostAttribute>()?.Template
            ?? action.GetCustomAttribute<HttpPatchAttribute>()?.Template
            ?? action.GetCustomAttribute<HttpDeleteAttribute>()?.Template;

        if (template is not null)
        {
            return template;
        }

        bool write =
            action.GetCustomAttribute<HttpPutAttribute>() is not null
            || action.GetCustomAttribute<HttpPostAttribute>() is not null
            || action.GetCustomAttribute<HttpPatchAttribute>() is not null
            || action.GetCustomAttribute<HttpDeleteAttribute>() is not null;

        return write
            ? action.DeclaringType?.GetCustomAttribute<RouteAttribute>()?.Template
            : null;
    }
}
