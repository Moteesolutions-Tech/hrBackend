using System.Text.Json;
using Motee.Domain.Reports;

namespace Motee.Infrastructure.Reports;

// Reads the filter clause out of a saved report's definition, and nothing else.
//
// The definition is held opaquely on purpose — the shape belongs to the Studio, and
// parsing it would mean a backend release every time the screen gains a control. That
// stays true of everything presentational: grouping, sort order, renamed columns,
// calculated fields and the output type are still never read here, and a delivered file
// is a plain table because of it.
//
// Filters are the exception, and B22 is why. They do not change how the file looks, they
// change which rows are in it, and a file built from the plain Filters alone delivered
// "everybody paid over 5,000,000" as everybody. The narrowest thing that fixes it is to
// read the filters, find the ones a file cannot honour, and refuse rather than send
// something wrong — which needs the operators and the match mode, and nothing else.
//
// Everything here fails towards "no richer filters". A definition that is absent,
// unparseable or shaped unexpectedly must not block a schedule: reports saved from the
// plainer Build Custom Report path have no definition at all, and a row somebody
// hand-edited should not make an existing report unschedulable. The one thing that is
// never treated as absent is an operator this code does not recognise — see
// ReportFilterOperator.Unknown.
internal static class ReportDefinitionJson
{
    public static (IReadOnlyList<ReportFilterClause> Clauses, ReportFilterMatch Match) Read(
        string? definition)
    {
        if (string.IsNullOrWhiteSpace(definition))
        {
            return ([], ReportFilterMatch.All);
        }

        try
        {
            using JsonDocument parsed = JsonDocument.Parse(definition);

            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
            {
                return ([], ReportFilterMatch.All);
            }

            return (ClausesIn(parsed.RootElement), MatchIn(parsed.RootElement));
        }
        catch (JsonException)
        {
            return ([], ReportFilterMatch.All);
        }
    }

    private static IReadOnlyList<ReportFilterClause> ClausesIn(JsonElement root)
    {
        if (!root.TryGetProperty("filters", out JsonElement filters)
            || filters.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<ReportFilterClause> clauses = [];

        foreach (JsonElement filter in filters.EnumerateArray())
        {
            if (filter.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? field = Text(filter, "field");

            // A filter naming no column cannot be checked against the report's columns
            // and cannot be honoured either. Skipped rather than counted: it is a broken
            // row, not a filter somebody is relying on.
            if (string.IsNullOrWhiteSpace(field))
            {
                continue;
            }

            clauses.Add(new ReportFilterClause
            {
                Field = field,
                Operator = OperatorFor(Text(filter, "op")),
                HasValue = !string.IsNullOrWhiteSpace(Text(filter, "value")),
            });
        }

        return clauses;
    }

    // Absent reads as All, which is the Studio's own default and the safer of the two:
    // All refuses nothing by itself, where Any would refuse every multi-filter report
    // over a missing property.
    private static ReportFilterMatch MatchIn(JsonElement root) =>
        string.Equals(Text(root, "match"), "any", StringComparison.OrdinalIgnoreCase)
            ? ReportFilterMatch.Any
            : ReportFilterMatch.All;

    // The Studio's vocabulary, which is theirs to extend. Anything else is Unknown, and
    // Unknown is undeliverable — a new operator must refuse a schedule rather than be
    // quietly dropped from the file.
    private static ReportFilterOperator OperatorFor(string? op) => op switch
    {
        "eq" => ReportFilterOperator.Eq,
        "neq" => ReportFilterOperator.Neq,
        "contains" => ReportFilterOperator.Contains,
        "gt" => ReportFilterOperator.Gt,
        "gte" => ReportFilterOperator.Gte,
        "lt" => ReportFilterOperator.Lt,
        "lte" => ReportFilterOperator.Lte,
        "empty" => ReportFilterOperator.Empty,
        "not_empty" => ReportFilterOperator.NotEmpty,
        _ => ReportFilterOperator.Unknown,
    };

    // Numbers as well as strings: a filter on a count or an amount may arrive as a JSON
    // number, and reading that as "nothing typed" would excuse the filter that most needs
    // refusing.
    private static string? Text(JsonElement owner, string property) =>
        owner.TryGetProperty(property, out JsonElement value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                _ => null,
            }
            : null;
}
