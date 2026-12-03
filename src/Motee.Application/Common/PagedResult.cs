namespace Motee.Application.Common;

public sealed record PagedResult<T>
{
    public required IReadOnlyList<T> Items { get; init; }

    public required int Page { get; init; }

    public required int PageSize { get; init; }

    public required int TotalItems { get; init; }

    public int TotalPages => PageSize == 0 ? 0 : (int)Math.Ceiling(TotalItems / (double)PageSize);

    public bool HasNextPage => Page < TotalPages;

    public static PagedResult<T> Empty(int page, int pageSize) =>
        new() { Items = [], Page = page, PageSize = pageSize, TotalItems = 0 };
}

public record PagedQuery
{
    public const int DefaultPageSize = 25;

    // A ceiling rather than a business rule: an unbounded page size lets one request
    // pull an entire tenant's data in a single response.
    public const int MaxPageSize = 200;

    private readonly int _page = 1;
    private readonly int _pageSize = DefaultPageSize;
    private readonly int _requestedPageSize = DefaultPageSize;

    public int Page
    {
        get => _page;
        init => _page = value < 1 ? 1 : value;
    }

    public int PageSize
    {
        get => _pageSize;
        init
        {
            _requestedPageSize = value;

            _pageSize = value switch
            {
                < 1 => DefaultPageSize,
                > MaxPageSize => MaxPageSize,
                _ => value,
            };
        }
    }

    // What the caller actually asked for, before the clamp above.
    //
    // Here because the clamp used to be the whole story, and it was quietly wrong at the
    // wire. The reports screen asks for 500 rows; it got 200, a 200 OK, and no sign that
    // 300 rows were missing. A short answer labelled as the whole answer is worse than
    // either a refusal or a smaller page, because only the first two are visible.
    //
    // The clamp stays, as a floor under internal callers that page from code —
    // DashboardService and LeaveYearEndService both set MaxPageSize deliberately and
    // never cross an HTTP boundary. What this adds is enough for that boundary to refuse
    // a request it cannot honour, and to name the figure that was asked for when it does.
    public int RequestedPageSize => _requestedPageSize;

    public bool ExceedsPageSizeCap => _requestedPageSize > MaxPageSize;

    public int Skip => (Page - 1) * PageSize;
}
