namespace Motee.Application.Search;

// The navbar search: one call across every kind the caller may see.
//
// One call rather than six, because the box is on every page and six round trips on
// every keystroke is the thing that makes a search feel broken. The kinds are queried
// in parallel server-side and merged.
public interface ISearchService
{
    Task<SearchResultDto> SearchAsync(
        SearchRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record SearchRequest
{
    public required string Query { get; init; }

    // Which kinds to search. Empty means every kind the caller may see — the ordinary
    // case for a navbar box, where somebody is typing a name without deciding first
    // what sort of thing it is.
    public IReadOnlyList<string>? Types { get; init; }

    // How many hits per kind, not in total. Per kind so that a company with two
    // thousand employees does not crowd documents out of the list entirely: the point
    // of a mixed search is that the other kinds are reachable.
    public int Limit { get; init; } = DefaultLimit;

    public const int DefaultLimit = 5;

    // A ceiling rather than a business rule. A command palette shows a handful per
    // group; anything more is a list screen's job, and an unbounded limit would make
    // this endpoint a way to page the whole company one letter at a time.
    public const int MaxLimit = 20;
}

public sealed record SearchResultDto
{
    public required IReadOnlyList<SearchHitDto> Hits { get; init; }

    // Which kinds were actually searched, so a client can tell "nothing matched" from
    // "you cannot see that kind" without guessing from an empty list.
    public required IReadOnlyList<string> Searched { get; init; }
}

public sealed record SearchHitDto
{
    // The kind's key, matching what the request takes.
    public required string Type { get; init; }

    public required string Group { get; init; }

    public required Guid Id { get; init; }

    public required string Title { get; init; }

    // One line under the title: a job title and department for a person, a category for
    // a document. Enough to tell two similar hits apart, which is the whole job of a
    // subtitle in a palette.
    public string? Subtitle { get; init; }

    // No URL. The client owns its own routes, and a backend inventing "/organization/
    // employees/{id}" would break the moment they reorganised their pages — the type
    // and the id are what it needs to build one.
}
