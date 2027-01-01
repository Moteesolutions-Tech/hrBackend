using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Motee.Api.Controllers;

namespace Motee.Tests.Unit;

// Route templates that ASP.NET will never match.
//
// POST /offboarding/{id}/actions/{action} answered 404 for its whole life. "action" is
// a reserved route value: the framework sets it to the method's own name, so the
// segment in the URL never reached the parameter, and nothing anywhere said so - the
// app started, the route appeared in the published list, and the call 404ed as though
// the record did not exist. It cost starting clearance, completing an exit and
// reactivating one: a whole corner of the product, found only by somebody testing the
// screens by hand.
//
// A build-time check rather than a comment, because the next person to reach for the
// obvious name for a verb segment will reach for the same one.
public partial class RouteTemplateTests
{
    [Fact]
    public void NoRouteUsesAReservedParameterName()
    {
        List<string> offenders = [];

        foreach (Type controller in typeof(EmployeesController).Assembly
            .GetTypes()
            .Where(type => typeof(ControllerBase).IsAssignableFrom(type) && !type.IsAbstract))
        {
            foreach (MethodInfo method in controller.GetMethods(
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                foreach (IRouteTemplateProvider route in method
                    .GetCustomAttributes<Attribute>()
                    .OfType<IRouteTemplateProvider>())
                {
                    if (route.Template is not string template)
                    {
                        continue;
                    }

                    foreach (Match match in Placeholder().Matches(template))
                    {
                        // The name up to any constraint or default: {action:int} and
                        // {action=x} are the same mistake as {action}.
                        string name = match.Groups["name"].Value
                            .Split(':', '=', '?')[0]
                            .Trim();

                        if (Reserved.Contains(name))
                        {
                            offenders.Add(
                                $"{controller.Name}.{method.Name}: \"{template}\" uses {{{name}}}");
                        }
                    }
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "MVC fills these route values itself, so the URL segment never reaches the "
            + "parameter and the route answers 404: " + string.Join("; ", offenders));
    }

    // area is on the list for the same reason, though nothing here uses areas.
    private static readonly HashSet<string> Reserved =
        new(StringComparer.OrdinalIgnoreCase) { "action", "controller", "area", "page", "handler" };

    [GeneratedRegex(@"\{(?<name>[^{}]+)\}")]
    private static partial Regex Placeholder();
}
