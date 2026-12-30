using Motee.Domain.Compensation;

// The static class and its namespace share a name, so inside this file the bare name is
// the namespace and the helpers on it are unreachable.
using Pay = Motee.Domain.Compensation.Compensation;

namespace Motee.Domain.Organisation;

// A department, its monthly budget, and what has been spent against it this year.
//
// Separate from BudgetCategory beside it, which splits a budget into shares. This is the
// other half of the same screen: the plan, and what has actually gone out against it.
public sealed record BudgetedDepartment
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    // Null where nobody has set one, which is not zero: a department with no budget has
    // no percentage to report, and showing 0% used against a budget of nothing reads as
    // a department spending nothing.
    public decimal? BudgetMonthly { get; init; }
}

// Somebody whose pay counts against a department, and the window they were in post for.
public sealed record BudgetedPerson
{
    public required Guid EmployeeId { get; init; }

    public Guid? DepartmentId { get; init; }

    // Null is read as "in post for the whole period". Imported records routinely have no
    // start date, and dropping those people would understate a department's payroll by
    // however many of them there are — the one direction a budget figure must not err.
    public DateOnly? StartDate { get; init; }

    public DateOnly? DateOfLeaving { get; init; }
}

// One approved change to somebody's pay. What the figure was, from when.
public sealed record BudgetedPay
{
    public required Guid EmployeeId { get; init; }

    public required DateOnly EffectiveDate { get; init; }

    public required decimal Amount { get; init; }

    public required SalaryPeriod Period { get; init; }

    public string? Currency { get; init; }
}

// One claim that has actually been paid out.
public sealed record BudgetedExpense
{
    public required Guid EmployeeId { get; init; }

    public required decimal Amount { get; init; }

    // When the money was spent, not when it was reimbursed. A claim incurred in December
    // and paid in January belongs to December's budget, which is the year finance closes
    // it against.
    public required DateOnly IncurredOn { get; init; }

    public string? Currency { get; init; }
}

public sealed record BudgetUsageRow
{
    public required Guid DepartmentId { get; init; }

    public required string DepartmentName { get; init; }

    public decimal? BudgetMonthly { get; init; }

    // The budget for the months counted, not the whole year: a department four months
    // into the year has not overspent by being a third of the way through its annual
    // budget, and comparing against the annual figure is how that reads.
    public decimal? BudgetToDate { get; init; }

    public decimal? BudgetAnnual { get; init; }

    public required decimal Salaries { get; init; }

    public required decimal Expenses { get; init; }

    public required decimal Used { get; init; }

    // Of the budget for the months counted. Null where there is no budget to measure
    // against — including a budget of zero, because every spend against nothing is
    // infinitely over and a number would be made up.
    public int? UsedPercent { get; init; }

    // How many months are in the figure, so a screen can say what period it covers
    // rather than implying a whole year.
    public required int Months { get; init; }

    public required DateOnly From { get; init; }

    public required DateOnly To { get; init; }

    // More than one currency went into these totals, so they have been added up without
    // being converted. Flagged rather than silently summed or silently dropped: a
    // company paying some people in GBP and others in NGN needs to know the figure is
    // not comparable, and refusing to show it at all helps nobody.
    public required bool MixedCurrency { get; init; }
}

// What a department has spent against its budget so far this year.
//
// Walked a month at a time rather than taken as today's payroll times the months
// elapsed. The shortcut is wrong for everybody who was given a raise in March, everybody
// who joined in May and everybody who left in February — which between them is most of
// the people a growing company's figure is about.
//
// Whole months, never pro-rated inside one. Payroll itself runs monthly, so a figure
// that splits March in half is a figure nothing can be reconciled against. What follows
// from that is stated where it bites: a raise dated mid-month counts from the following
// month, and somebody who joined mid-month counts for the whole of the month they
// joined.
public static class BudgetUsage
{
    public static IReadOnlyList<BudgetUsageRow> Of(
        IReadOnlyList<BudgetedDepartment> departments,
        IReadOnlyList<BudgetedPerson> people,
        IReadOnlyList<BudgetedPay> pay,
        IReadOnlyList<BudgetedExpense> expenses,
        DateOnly today)
    {
        // January to the month in hand, inclusive. The current month counts as used
        // because people are being paid for it — a figure that waits for the month to
        // close reads as a department underspending by a month all year.
        DateOnly from = new(today.Year, 1, 1);
        DateOnly to = new(today.Year, today.Month, DateTime.DaysInMonth(today.Year, today.Month));

        Dictionary<Guid, List<BudgetedPay>> byPerson = pay
            .GroupBy(line => line.EmployeeId)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderBy(line => line.EffectiveDate)
                    .ToList());

        Dictionary<Guid, List<BudgetedExpense>> claims = expenses
            .Where(claim => claim.IncurredOn >= from && claim.IncurredOn <= to)
            .GroupBy(claim => claim.EmployeeId)
            .ToDictionary(group => group.Key, group => group.ToList());

        List<BudgetUsageRow> rows = [];

        foreach (BudgetedDepartment department in departments)
        {
            // People with no department are not counted anywhere. There is no row for
            // them to go in, and inventing one would put a figure on a screen that no
            // budget was ever set against.
            BudgetedPerson[] theirs =
                [.. people.Where(person => person.DepartmentId == department.Id)];

            HashSet<string> currencies = new(StringComparer.OrdinalIgnoreCase);
            decimal salaries = 0m;

            for (int month = 1; month <= today.Month; month++)
            {
                DateOnly start = new(today.Year, month, 1);
                DateOnly end = new(today.Year, month, DateTime.DaysInMonth(today.Year, month));

                foreach (BudgetedPerson person in theirs)
                {
                    if (!InPost(person, start, end))
                    {
                        continue;
                    }

                    // Read at the point in the month they were actually on the payroll,
                    // which for somebody who joined mid-month is the day they joined
                    // rather than the first of the month — otherwise their first month
                    // is costed at a rate that did not exist yet, which is nothing.
                    DateOnly asAt = person.StartDate is DateOnly started && started > start
                        ? started
                        : start;

                    BudgetedPay? rate = byPerson.TryGetValue(person.EmployeeId, out List<BudgetedPay>? lines)
                        ? lines.LastOrDefault(line => line.EffectiveDate <= asAt)
                        : null;

                    if (rate is null)
                    {
                        continue;
                    }

                    salaries += Pay.Monthly(rate.Amount, rate.Period);

                    if (rate.Currency is string currency && currency.Length > 0)
                    {
                        currencies.Add(currency);
                    }
                }
            }

            decimal spent = 0m;

            foreach (BudgetedPerson person in theirs)
            {
                if (!claims.TryGetValue(person.EmployeeId, out List<BudgetedExpense>? paid))
                {
                    continue;
                }

                foreach (BudgetedExpense claim in paid)
                {
                    spent += claim.Amount;

                    if (claim.Currency is string currency && currency.Length > 0)
                    {
                        currencies.Add(currency);
                    }
                }
            }

            decimal used = Money(salaries + spent);
            decimal? budgetToDate = department.BudgetMonthly is decimal monthly
                ? Money(monthly * today.Month)
                : null;

            rows.Add(new BudgetUsageRow
            {
                DepartmentId = department.Id,
                DepartmentName = department.Name,
                BudgetMonthly = department.BudgetMonthly,
                BudgetToDate = budgetToDate,
                BudgetAnnual = department.BudgetMonthly is decimal annual
                    ? Money(annual * Pay.MonthsInAYear)
                    : null,
                Salaries = Money(salaries),
                Expenses = Money(spent),
                Used = used,
                UsedPercent = budgetToDate is decimal against && against > 0m
                    ? (int)Math.Round(used / against * 100m, MidpointRounding.AwayFromZero)
                    : null,
                Months = today.Month,
                From = from,
                To = to,
                MixedCurrency = currencies.Count > 1,
            });
        }

        return [.. rows.OrderBy(row => row.DepartmentName, StringComparer.Ordinal)];
    }

    // On the payroll for any part of this month. A leaver is paid for the month they
    // left in, and somebody who joined on the 28th is paid for the three days.
    private static bool InPost(BudgetedPerson person, DateOnly start, DateOnly end) =>
        (person.StartDate is not DateOnly started || started <= end)
        && (person.DateOfLeaving is not DateOnly left || left >= start);

    private static decimal Money(decimal amount) =>
        Math.Round(amount, 2, MidpointRounding.AwayFromZero);
}
