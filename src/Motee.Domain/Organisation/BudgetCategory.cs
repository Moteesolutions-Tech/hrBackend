using Motee.Domain.Common;

namespace Motee.Domain.Organisation;

// How a company splits a department's monthly budget.
//
// The percentage is stored and the amount is worked out from the department's
// own BudgetMonthly on every read. A stored amount would disagree with the
// budget above it the first time somebody revised one, and nothing could say
// which of the two was right.
//
// Per company rather than per department. Five companies have five different
// ideas of what a department spends money on, but one company's departments
// are compared against each other and would stop being comparable if each kept
// its own list.
public class BudgetCategory : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public required string Name { get; set; }

    // Nought to a hundred. The set may add up to less — HR building the list a
    // row at a time is under a hundred for most of the time they are doing it
    // — but never to more.
    public decimal Percentage { get; set; }

    // The order the screen draws them in. Saved from the position in the
    // request rather than sorted by name or by size: re-sorting on every save
    // would make the chart jump about while somebody edits it.
    public int SortOrder { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public enum BudgetCategoryRefusal
{
    None,
    NameRequired,

    // Two bars with one label; nobody reading the chart could tell which was
    // which. Compared without regard to case.
    DuplicateName,

    PercentageOutOfRange,

    // The set adds up to more than the budget there is.
    OverAllocated,

    TooMany,
}

public static class BudgetCategories
{
    public const int LongestName = 100;

    // More than this is not a budget split, it is a ledger — and the screen
    // draws one bar each.
    public const int Most = 20;

    // What a company starts with, so the department screen has something to
    // draw before anybody configures anything. Seeded into the table at
    // registration rather than returned when the table is empty: a fallback is
    // a second place the list lives, and the day somebody deletes a category it
    // would come back.
    public static readonly IReadOnlyList<(string Name, decimal Percentage)> Seeds =
    [
        ("Salaries & Benefits", 72m),
        ("Equipment & Tools", 12m),
        ("Travel & Logistics", 6m),
        ("Training & Learning", 5m),
        ("Miscellaneous", 5m),
    ];

    public static BudgetCategoryRefusal Check(
        IReadOnlyList<(string? Name, decimal Percentage)> categories)
    {
        if (categories.Count > Most)
        {
            return BudgetCategoryRefusal.TooMany;
        }

        if (categories.Any(category => string.IsNullOrWhiteSpace(category.Name)))
        {
            return BudgetCategoryRefusal.NameRequired;
        }

        if (categories
            .Select(category => category.Name!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() != categories.Count)
        {
            return BudgetCategoryRefusal.DuplicateName;
        }

        if (categories.Any(category => category.Percentage is < 0m or > 100m))
        {
            return BudgetCategoryRefusal.PercentageOutOfRange;
        }

        // Exactly a hundred is the normal case, so this is strictly greater.
        return categories.Sum(category => category.Percentage) > 100m
            ? BudgetCategoryRefusal.OverAllocated
            : BudgetCategoryRefusal.None;
    }

    // Rounded to the minor unit. The percentages are the company's decision and
    // the amounts follow from them, so this rounds each line rather than
    // apportioning a remainder — a split that adds up to a kobo less than the
    // budget is honest, and silently moving that kobo into the largest line
    // would make one category's figure depend on the others.
    public static decimal? Amount(decimal? budgetMonthly, decimal percentage) =>
        budgetMonthly is decimal budget
            ? Math.Round(budget * percentage / 100m, 2, MidpointRounding.AwayFromZero)
            : null;
}
