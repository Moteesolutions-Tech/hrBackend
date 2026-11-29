using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Contracts;
using Motee.Application.Search;

namespace Motee.Api.Controllers;

// The navbar search: one call across every kind the caller may see.
//
// No [RequiresPermission], and like ReportsController this is the safer choice rather
// than the laxer one. A search spans six modules at once, so there is no single module
// permission that could gate it — and gating on any one of them would either lock the
// box for most of the company or admit everybody to all of it.
//
// Instead each kind narrows its own results to what the caller can already see, inside
// the module that owns the rule. Signed in is still required: without it there is no
// viewer to narrow by, and every kind resolves to nothing.
//
// See SearchCatalogue for why the staff directory is deliberately unnarrowed, and what
// keeps that safe — the four fields a hit carries, not a permission.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/search")]
[Authorize]
public class SearchController(ISearchService search) : ApiControllerBase
{
    // GET rather than POST, unlike /reports/run: a search term is short, it belongs in
    // a URL a client can cache and a user can bookmark, and there is no column list or
    // filter map to carry. The term does end up in logs, which is the trade — and it is
    // the right way round here, because a navbar query is not somebody's private filter
    // over the company's pay.
    [HttpGet]
    [ProducesResponseType<SearchResultDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Search(
        [FromQuery] string q,
        [FromQuery] string? types,
        [FromQuery] int? limit,
        CancellationToken cancellationToken) =>
        Ok(await search.SearchAsync(
            new SearchRequest
            {
                Query = q ?? string.Empty,

                // Comma-separated, because that is what a query string does naturally
                // and `?types=employee,document` reads better than repeating the key.
                Types = types?
                    .Split(',', StringSplitOptions.RemoveEmptyEntries
                        | StringSplitOptions.TrimEntries),
                Limit = limit ?? SearchRequest.DefaultLimit,
            },
            cancellationToken));

    // What the box can search, so a client can label its groups from the server rather
    // than keeping its own copy of the list and getting out of step with it.
    [HttpGet("kinds")]
    [ProducesResponseType<IReadOnlyList<SearchableKind>>(StatusCodes.Status200OK)]
    public IActionResult Kinds() => Ok(SearchCatalogue.All);
}
