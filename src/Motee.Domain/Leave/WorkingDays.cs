namespace Motee.Domain.Leave;

// How many days a leave request actually costs somebody.
//
// The naive answer — end minus start — charges people for the weekend, and the frontend's
// current answer counts Monday to Friday but ignores public holidays entirely. Both are
// wrong in the direction that takes days off staff who did not take them, which is the
// kind of error people notice at the end of the year and cannot reconstruct.
public static class WorkingDays
{
    // The week when nothing better is known. Not a definition of "the weekend" — it is
    // the shape of a contract nobody has recorded yet.
    private static readonly HashSet<DayOfWeek> MondayToFriday =
    [
        DayOfWeek.Monday,
        DayOfWeek.Tuesday,
        DayOfWeek.Wednesday,
        DayOfWeek.Thursday,
        DayOfWeek.Friday,
    ];

    // Public holidays are passed in rather than looked up here, because which days are
    // holidays depends on the country and the tenant — a Nigerian company and a UK one
    // share almost none of them, and either may add days of their own.
    //
    // workingWeekdays is the pattern the person is contracted to, from their work
    // schedule. Null or empty means none is recorded, and the week falls back to Monday
    // to Friday — which is what every existing booking was costed against, so a
    // deployment must not quietly recost them.
    public static decimal Between(
        DateOnly start,
        DateOnly end,
        IReadOnlySet<DateOnly> publicHolidays,
        bool excludePublicHolidays = true,
        IReadOnlySet<DayOfWeek>? workingWeekdays = null)
    {
        if (end < start)
        {
            return 0m;
        }

        int days = 0;

        for (DateOnly day = start; day <= end; day = day.AddDays(1))
        {
            if (IsWorkingDay(day, publicHolidays, excludePublicHolidays, workingWeekdays))
            {
                days++;
            }
        }

        return days;
    }

    // A half day is still one calendar day; it just costs half.
    //
    // Only meaningful for a single-day request — "half of a fortnight" is not something
    // anybody means, and allowing it would let somebody book ten days and be charged
    // five.
    public static decimal ForRequest(
        DateOnly start,
        DateOnly end,
        bool isHalfDay,
        IReadOnlySet<DateOnly> publicHolidays,
        bool excludePublicHolidays = true,
        IReadOnlySet<DayOfWeek>? workingWeekdays = null)
    {
        decimal full = Between(start, end, publicHolidays, excludePublicHolidays, workingWeekdays);

        return isHalfDay && start == end && full > 0 ? 0.5m : full;
    }

    // Whether this day is one the person was going to work.
    //
    // Read from their schedule where there is one. A day they are not contracted to is
    // not leave: charging a three-day-a-week part-timer five days for a week off took
    // the part-time reduction twice, once from their pro-rated allowance and again from
    // every request they made against it.
    //
    // With no schedule, Saturday and Sunday are the days off. That is right for both
    // countries this product serves, and a company working Sunday to Thursday now says
    // so through a work schedule rather than needing the rule changed.
    public static bool IsWorkingDay(
        DateOnly day,
        IReadOnlySet<DateOnly> publicHolidays,
        bool excludePublicHolidays = true,
        IReadOnlySet<DayOfWeek>? workingWeekdays = null)
    {
        if (!Pattern(workingWeekdays).Contains(day.DayOfWeek))
        {
            return false;
        }

        return !excludePublicHolidays || !publicHolidays.Contains(day);
    }

    // An empty set is "nothing recorded", never "no working days". Honouring it
    // literally would cost every request zero and stop charging leave altogether.
    private static IReadOnlySet<DayOfWeek> Pattern(IReadOnlySet<DayOfWeek>? workingWeekdays) =>
        workingWeekdays is { Count: > 0 } ? workingWeekdays : MondayToFriday;
}
