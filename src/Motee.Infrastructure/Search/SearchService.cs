using Motee.Application.Announcements;
using Motee.Application.Auth;
using Motee.Application.Authorization;
using Motee.Application.Common;
using Motee.Application.Documents;
using Motee.Application.Employees;
using Motee.Application.Search;
using Motee.Domain.Authorization;

namespace Motee.Infrastructure.Search;

// The navbar search.
//
// Each kind is read through its own module's service rather than queried here, for the
// same reason the report providers are: the narrowing rule for a kind lives with that
// kind, and a search that reimplemented "may they see this" would be a second copy of
// a rule we have already got wrong once this year.
//
// So this class does three things and no more: work out which kinds to search, ask each
// one, and merge. Where a hit may be seen is decided inside the services.
internal sealed class SearchService(
    IEmployeeService employees,
    IDocumentService documents,
    IAnnouncementService announcements,
    Application.Knowledge.IKnowledgeService knowledge,
    Application.Helpdesk.IHelpdeskService helpdesk,
    ICurrentEmployee currentEmployee,
    IUserPermissions permissions,
    IRequestContext requestContext) : ISearchService
{
    public async Task<SearchResultDto> SearchAsync(
        SearchRequest request,
        CancellationToken cancellationToken = default)
    {
        string term = request.Query?.Trim() ?? string.Empty;

        IReadOnlyList<SearchableKind> kinds = SearchCatalogue.Resolve(request.Types);

        // Two characters before anything is read. A single letter matches most of the
        // company and the result is noise, and a command palette fires a request on
        // every keystroke — so the cheapest thing to do with "a" is nothing.
        if (term.Length < MinimumTerm || kinds.Count == 0)
        {
            return new SearchResultDto
            {
                Hits = [],
                Searched = [.. kinds.Select(kind => kind.Key)],
            };
        }

        int limit = Math.Clamp(request.Limit, 1, SearchRequest.MaxLimit);

        (AccessLevelPermissions? held, bool isOwner) = await HeldAsync(cancellationToken);

        Guid? me = await currentEmployee.IdAsync(cancellationToken);

        List<SearchHitDto> hits = [];

        foreach (SearchableKind kind in kinds)
        {
            // Resolved per kind, against that kind's own module. One viewer shared
            // across the kinds was the first version of this and it was wrong: the
            // directory is deliberately unnarrowed, so a viewer built for it reached
            // everything — and reusing it for documents made the document reach rule
            // short-circuit to true. A test caught it, which is the only reason it is
            // not in the product.
            Viewer viewer = Viewer.Of(
                SearchCatalogue.ScopeFor(kind, held, isOwner), me);

            hits.AddRange(kind.Kind switch
            {
                SearchKind.Employee => await DirectoryAsync(kind, term, limit, cancellationToken),
                SearchKind.Document => await DocumentsAsync(
                    kind, term, limit, viewer, cancellationToken),
                SearchKind.Announcement => await AnnouncementsAsync(
                    kind, term, limit, cancellationToken),
                SearchKind.Knowledge => await KnowledgeAsync(
                    kind, term, limit, cancellationToken),
                SearchKind.Ticket => await TicketsAsync(
                    kind, term, limit, cancellationToken),

                // Unreachable through the catalogue, which only declares kinds with a
                // rule behind them. Here so that declaring one without a reader fails
                // loudly in a test rather than quietly returning nothing.
                _ => throw new InvalidOperationException(
                    $"No reader for search kind '{kind.Key}'."),
            });
        }

        return new SearchResultDto
        {
            Hits = hits,
            Searched = [.. kinds.Select(kind => kind.Key)],
        };
    }

    public const int MinimumTerm = 2;

    private async Task<(AccessLevelPermissions? Held, bool IsOwner)> HeldAsync(
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(requestContext.UserId, out Guid userId))
        {
            return (AccessLevelPermissions.Nothing, false);
        }

        ResolvedPermissions resolved = await permissions.ForAsync(userId, cancellationToken);

        return (resolved.Permissions, resolved.IsOwner);
    }

    // The staff directory, deliberately unnarrowed — see SearchCatalogue for why, and
    // for what makes it safe.
    //
    // What makes it safe is here: the hit carries a name, a job title, a department and
    // an employee number, which are the things printed on a pass. Adding a field to
    // SearchHitDto is the way this would stop being safe, so anything beyond those four
    // belongs on the employee's own record behind its own permission.
    private async Task<IReadOnlyList<SearchHitDto>> DirectoryAsync(
        SearchableKind kind,
        string term,
        int limit,
        CancellationToken cancellationToken)
    {
        PagedResult<EmployeeListItemDto> found = await employees.ListAsync(
            new EmployeeQuery
            {
                Scope = DataScope.Everything,
                Search = term,
                Page = 1,
                PageSize = limit,
            },
            cancellationToken);

        return
        [
            .. found.Items.Select(employee => new SearchHitDto
            {
                Type = kind.Key,
                Group = kind.Group,
                Id = employee.Id,
                Title = employee.Name,

                // Job title and department together, because either alone fails to
                // tell two people with the same name apart — which is the one job a
                // subtitle has in a palette.
                Subtitle = Joined(employee.JobTitle, employee.Department),
            }),
        ];
    }

    private async Task<IReadOnlyList<SearchHitDto>> DocumentsAsync(
        SearchableKind kind,
        string term,
        int limit,
        Viewer viewer,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<DocumentDto> found = await documents.SearchAsync(
            term, viewer, limit, cancellationToken);

        return
        [
            .. found.Select(document => new SearchHitDto
            {
                Type = kind.Key,
                Group = kind.Group,
                Id = document.Id,
                Title = document.Name,
                Subtitle = Joined(document.Category.ToString(), document.FolderName),
            }),
        ];
    }

    // The employee's own feed, filtered. FeedAsync already means "live and addressed to
    // them", which is exactly the narrowing a search needs — so this reads it rather
    // than working out the audience a second time.
    //
    // Filtered in memory because the feed is a short list by construction: what one
    // person is currently being told. A query against the whole announcement table
    // would have to resolve the audience rules again, which is the copy worth avoiding.
    private async Task<IReadOnlyList<SearchHitDto>> AnnouncementsAsync(
        SearchableKind kind,
        string term,
        int limit,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AnnouncementDto> feed = await announcements.FeedAsync(cancellationToken);

        return
        [
            .. feed
                .Where(announcement =>
                    announcement.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || announcement.Body.Contains(term, StringComparison.OrdinalIgnoreCase))
                .Take(limit)
                .Select(announcement => new SearchHitDto
                {
                    Type = kind.Key,
                    Group = kind.Group,
                    Id = announcement.Id,
                    Title = announcement.Title,
                    Subtitle = announcement.Type.ToString(),
                }),
        ];
    }

    // Published articles, searched by the module's own query rather than filtered here.
    //
    // PublishedAsync already means "what the company can read", which is the narrowing
    // a search needs — and its KnowledgeQuery carries a Search term that spans title,
    // summary and body, so the term goes into the query and the database does the work.
    private async Task<IReadOnlyList<SearchHitDto>> KnowledgeAsync(
        SearchableKind kind,
        string term,
        int limit,
        CancellationToken cancellationToken)
    {
        Application.Knowledge.KnowledgeListDto found = await knowledge.PublishedAsync(
            new Application.Knowledge.KnowledgeQuery { Search = term, PageSize = limit },
            cancellationToken);

        return
        [
            .. found.Articles.Items.Select(article => new SearchHitDto
            {
                Type = kind.Key,
                Group = kind.Group,
                Id = article.Id,
                Title = article.Title,
                Subtitle = article.Category.ToString(),
            }),
        ];
    }

    // The caller's own tickets, filtered in memory.
    //
    // MineAsync takes no term, and that is the trade being made deliberately: it is
    // the one read that already means "mine", and one person's tickets are a short
    // list. Searching the whole ticket table with a term would mean resolving who may
    // see which ticket a second time, which is the copy worth avoiding — the same
    // reasoning as the announcement feed above.
    private async Task<IReadOnlyList<SearchHitDto>> TicketsAsync(
        SearchableKind kind,
        string term,
        int limit,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<Application.Helpdesk.TicketDto> mine =
            await helpdesk.MineAsync(cancellationToken);

        return
        [
            .. mine
                .Where(ticket =>
                    ticket.Subject.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || ticket.Reference.Contains(term, StringComparison.OrdinalIgnoreCase))
                .Take(limit)
                .Select(ticket => new SearchHitDto
                {
                    Type = kind.Key,
                    Group = kind.Group,
                    Id = ticket.Id,
                    Title = ticket.Subject,

                    // The reference is what somebody quotes in a chase-up email, so it
                    // earns its place next to the status.
                    Subtitle = Joined(ticket.Reference, ticket.Status.ToString()),
                }),
        ];
    }

    // "Engineer · Engineering", or whichever half exists. Null when neither does, so a
    // client shows nothing rather than a stray separator.
    private static string? Joined(string? left, string? right)
    {
        string[] parts =
        [
            .. new[] { left, right }
                .Where(part => !string.IsNullOrWhiteSpace(part))
                .Select(part => part!),
        ];

        return parts.Length == 0 ? null : string.Join(" · ", parts);
    }
}
