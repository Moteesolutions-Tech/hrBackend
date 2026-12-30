namespace Motee.Domain.Reports;

// The filter operators the Report Studio can put on a report.
//
// Held here because of what depends on them, which is not display: a delivered file is
// built from the saved report's plain Filters — equality, AND, one per column — and a
// report whose real filters are richer than that would be delivered as a file containing
// rows the report does not show. "Everybody earning over 5,000,000" sent as everybody.
//
// Unknown is the point of the enum rather than an afterthought. The Studio owns this
// vocabulary and may add to it; an operator this backend has never heard of has to count
// as one the file cannot honour, because the alternative is silently ignoring it.
public enum ReportFilterOperator
{
    Unknown,

    // The only one a delivered file can honour: the saved report's Filters is a
    // column-to-value dictionary, which can say nothing else.
    Eq,

    Neq,
    Contains,
    Gt,
    Gte,
    Lt,
    Lte,

    // These two need no value, which is why they are not simply Eq against an empty
    // string — a column that is empty and a column equal to "" are different questions
    // once a type is involved.
    Empty,
    NotEmpty,
}

// How a report's filters combine.
public enum ReportFilterMatch
{
    All,
    Any,
}

// One filter as the Studio stores it, stripped to what decides whether a file can honour
// it. The value is deliberately absent: the Studio translates what somebody typed into
// what the server stores — "Full Time" on screen is FullTime in the column — so comparing
// values here would refuse perfectly good reports over a translation this layer cannot do.
public sealed record ReportFilterClause
{
    public required string Field { get; init; }

    public required ReportFilterOperator Operator { get; init; }

    // A filter with nothing typed into it does nothing, exactly as the Studio treats it.
    // Counting these would refuse a report over a filter row somebody added and left
    // blank.
    public bool HasValue { get; init; } = true;
}

public static class ReportFilters
{
    // Whether a filter can survive into a delivered file.
    //
    // Blank ones are not filters at all. Empty and NotEmpty need no value and are still
    // not expressible, so they are refused on the operator rather than on the blank.
    public static bool InUse(ReportFilterClause clause) =>
        clause.HasValue
        || clause.Operator is ReportFilterOperator.Empty or ReportFilterOperator.NotEmpty;

    // The filters a delivered file would silently drop.
    //
    // Three ways to be undeliverable, and all three change which rows are in the file:
    //
    //   - an operator other than equality, which Filters cannot express at all;
    //   - match-any, because a dictionary of filters is read as AND, so saving half of an
    //     OR would narrow a report that was meant to widen;
    //   - two filters on one column, because the second would overwrite the first.
    //
    // Returns the fields, not a count, so a refusal can name the column somebody has to
    // change rather than telling them the number of things wrong with it.
    public static IReadOnlyList<string> CannotBeDelivered(
        IReadOnlyList<ReportFilterClause> clauses,
        ReportFilterMatch match)
    {
        List<ReportFilterClause> live = [.. clauses.Where(InUse)];

        if (match == ReportFilterMatch.Any && live.Count > 1)
        {
            return [.. live.Select(clause => clause.Field).Distinct(StringComparer.Ordinal)];
        }

        List<string> lost = [];
        HashSet<string> seen = new(StringComparer.Ordinal);

        foreach (ReportFilterClause clause in live)
        {
            if (clause.Operator != ReportFilterOperator.Eq || !seen.Add(clause.Field))
            {
                lost.Add(clause.Field);
            }
        }

        return lost;
    }
}
