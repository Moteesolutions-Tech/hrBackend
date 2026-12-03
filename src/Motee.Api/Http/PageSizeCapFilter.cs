using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Motee.Api.Contracts;
using Motee.Application.Common;

namespace Motee.Api.Http;

// Refuses a request for more rows than the API will serve, instead of serving fewer and
// saying nothing.
//
// PagedQuery clamps: ask for 500 and you get 200. That is right for internal callers,
// which page from code and want a ceiling they cannot cross by accident. At the wire it
// was quietly wrong — the reports screen asks for 500, so every report over 200 rows
// came back truncated, with a 200 OK and nothing in the response a client was reading to
// say so. Of the three ways to handle it, silent truncation is the worst, because a
// refusal is visible, a smaller page is visible, and a short answer presented as the
// whole answer is not.
//
// Global rather than per endpoint, because there are sixty-odd paged endpoints and the
// one that was wrong is not special. The clamp inside PagedQuery stays underneath for
// everything that never comes through here.
internal sealed class PageSizeCapFilter : IActionFilter
{
    // The two endpoints that take page size as a loose integer rather than as a bound
    // query record — the employee list and the asset register. A check that only looked
    // for a PagedQuery would miss both, and the employee list is the largest table in
    // the product.
    private const string LooseParameter = "pageSize";

    public void OnActionExecuting(ActionExecutingContext context)
    {
        if (Asked(context) is not int asked)
        {
            return;
        }

        // Named numbers, both of them. "pageSize cannot be more than 200" leaves the
        // client wondering whether this is about their request at all; saying what they
        // asked for makes it obvious, and telling them the whole set is still reachable
        // stops the next person assuming the data is gone.
        context.Result = new ObjectResult(ServiceResponse<object?>.Failure(
            MoteeStatusCodes.InvalidRequest,
            $"pageSize cannot be more than {PagedQuery.MaxPageSize}, and you asked for "
            + $"{asked}. Read the rest with page=2 onwards, or export the whole set as a "
            + "file."))
        {
            StatusCode = MoteeStatusCodes.ToHttpStatus(MoteeStatusCodes.InvalidRequest),
        };
    }

    public void OnActionExecuted(ActionExecutedContext context)
    {
    }

    // The size that was asked for, if it was over the cap. Null means there is nothing
    // to refuse — either the action does not page or the request was within the limit.
    private static int? Asked(ActionExecutingContext context)
    {
        foreach ((string name, object? argument) in context.ActionArguments)
        {
            switch (argument)
            {
                case PagedQuery query when query.ExceedsPageSizeCap:
                    return query.RequestedPageSize;

                case int loose
                    when loose > PagedQuery.MaxPageSize
                        && string.Equals(name, LooseParameter, StringComparison.OrdinalIgnoreCase):
                    return loose;
            }
        }

        return null;
    }
}
