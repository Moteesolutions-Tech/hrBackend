using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Reports;

// How a report filter's value is read, in one place.
//
// One copy because there are now two things reading the same filter map — the rows and
// the totals — and they have to agree. A summary that resolved "department =
// Engineering" differently from the grid beneath it would put a figure above a table
// that contradicts it, which is the exact failure the totals exist to prevent.
internal static class ReportFilterReading
{
    public static string? Value(IReadOnlyDictionary<string, string?>? filters, string key)
    {
        if (filters is null)
        {
            return null;
        }

        string? value = filters.FirstOrDefault(pair =>
            string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    // False when a value was sent and does not parse, which the caller turns into no
    // rows. Asking for status "Purple" and getting the whole table back would be the
    // worst of the available answers.
    public static bool TryParse<T>(string? value, out T? parsed) where T : struct, Enum
    {
        parsed = null;

        if (value is null)
        {
            return true;
        }

        if (!Enum.TryParse(value, ignoreCase: true, out T result))
        {
            return false;
        }

        parsed = result;

        return true;
    }

    public static DateOnly? Day(string? value) =>
        DateOnly.TryParseExact(
            value,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out DateOnly parsed)
            ? parsed
            : null;

    // A literal, not a pattern. Without this a department called "R_D" would match
    // "RAD" and "R&D" alike, because _ is a single-character wildcard.
    public static string Escaped(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}

// The filters that arrive as a name and have to become an id.
//
// Resolved by name because that is what a report filter carries and what somebody typed.
// Exact and case-insensitive: a contains would make "Engineering" ambiguous in a company
// with "Engineering" and "Engineering Support".
internal sealed class ReportLookups(MoteeDbContext dbContext)
{
    public async Task<Guid?> DepartmentIdAsync(
        string? name,
        CancellationToken cancellationToken = default)
    {
        if (name is null)
        {
            return null;
        }

        // ILike with no wildcards: a case-insensitive exact match, which is what
        // Postgres gives and what the rest of this codebase uses for the same job.
        List<Guid> matches = await dbContext.Departments
            .AsNoTracking()
            .Where(department => EF.Functions.ILike(
                department.Name, ReportFilterReading.Escaped(name), "\\"))
            .Select(department => department.Id)
            .ToListAsync(cancellationToken);

        // Exactly one, or nothing. Two departments matching one name is a company where
        // the filter is ambiguous, and picking the first would answer a question nobody
        // asked.
        return matches.Count == 1 ? matches[0] : null;
    }

    public async Task<Guid?> LeaveTypeIdAsync(
        string? name,
        CancellationToken cancellationToken = default)
    {
        if (name is null)
        {
            return null;
        }

        List<Guid> matches = await dbContext.LeaveTypes
            .AsNoTracking()
            .Where(type => EF.Functions.ILike(
                type.Name, ReportFilterReading.Escaped(name), "\\"))
            .Select(type => type.Id)
            .ToListAsync(cancellationToken);

        return matches.Count == 1 ? matches[0] : null;
    }
}
