namespace Motee.Domain.Recruitment;

// Where a role is advertised, and the named filters HR built off its application form.
//
// Both are vacancy configuration: read with the row, never queried across, and changed
// from the same builder screen. So both live as jsonb on the vacancy beside the
// application form and the advert, for the same reason those do.

// One named, reusable filter over the application form's answers — "First class",
// "Has a driving licence", "Lagos-based".
//
// Applied on the stage tabs rather than stored against a candidate, so this is a saved
// question, not a saved answer. That matters: HR edits the form while applications are
// arriving, and a filter is only worth keeping if it still refers to something askable.
public sealed record VacancyFilterConstraint
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    // Whether every condition must hold, or any one of them.
    public FilterMatch Match { get; init; } = FilterMatch.All;

    public IReadOnlyList<FilterCondition> Conditions { get; init; } = [];
}

public enum FilterMatch
{
    All,
    Any,
}

public sealed record FilterCondition
{
    // Names an ApplicationFormField.Id on this vacancy's own form.
    public required string FieldId { get; init; }

    public FilterOperator Operator { get; init; } = FilterOperator.Eq;

    public required string Value { get; init; }
}

public enum FilterOperator
{
    Eq,
    Neq,
    Gte,
    Lte,
    Includes,
}

public enum VacancyPostingRefusal
{
    None,

    // A filter with no name is one nobody can pick off the stage tabs.
    FilterNameRequired,

    // A filter with no conditions matches everybody, which is the same as no filter at
    // all while looking like a shortlist.
    FilterHasNoConditions,

    // A condition naming a question the form does not ask.
    //
    // Refused rather than ignored, which is the same call ReportCatalogue makes for a
    // filter over a column that is not there: a filter that quietly matches nothing is a
    // shortlist of nobody, and it looks right doing it. HR deleting a question has to
    // mean removing the filters built on it, not leaving them to fail silently.
    UnknownField,

    TooManyFilters,

    TooManyPostingSites,

    // A publish date in the past. The job publishes anything due "today or earlier", so
    // a backdated date would go out on the next sweep — which is almost never what
    // somebody picking a date meant, and is indistinguishable from a typo.
    PublishDateInThePast,

    // Scheduled to publish after it stops accepting applications, which is a vacancy
    // that would go live already closed.
    PublishDateAfterExpiry,
}

public static class VacancyPostings
{
    public const int MostFilters = 25;

    public const int MostPostingSites = 20;

    public const int LongestFilterName = 120;

    public const int LongestSiteId = 60;

    // Deliberately not a fixed vocabulary.
    //
    // The boards live in the client's own POSTING_PLATFORMS list, and every company's
    // set is different — a Nigerian employer posts to Jobberman and the NYSC portal, a
    // UK one does not. Validating against a backend list would make every new board a
    // release here, and refusing an id we have not heard of would break a screen that was
    // right. So the ids are opaque: bounded in number and length, not in meaning.
    public static VacancyPostingRefusal CheckSites(IReadOnlyCollection<string> siteIds) =>
        siteIds.Count > MostPostingSites
            ? VacancyPostingRefusal.TooManyPostingSites
            : VacancyPostingRefusal.None;

    // The offending filter or condition is named back, because "one of your filters is
    // wrong" on a screen holding eight of them is not an error message.
    public static VacancyPostingRefusal CheckFilters(
        IReadOnlyCollection<VacancyFilterConstraint> filters,
        IReadOnlyCollection<ApplicationFormField> form,
        out string? offending)
    {
        offending = null;

        if (filters.Count > MostFilters)
        {
            return VacancyPostingRefusal.TooManyFilters;
        }

        foreach (VacancyFilterConstraint filter in filters)
        {
            if (string.IsNullOrWhiteSpace(filter.Name))
            {
                return VacancyPostingRefusal.FilterNameRequired;
            }

            if (filter.Conditions.Count == 0)
            {
                offending = filter.Name.Trim();

                return VacancyPostingRefusal.FilterHasNoConditions;
            }

            foreach (FilterCondition condition in filter.Conditions)
            {
                if (!form.Any(field => string.Equals(
                    field.Id, condition.FieldId, StringComparison.Ordinal)))
                {
                    offending = filter.Name.Trim();

                    return VacancyPostingRefusal.UnknownField;
                }
            }
        }

        return VacancyPostingRefusal.None;
    }

    // Due means today or earlier, not exactly today: a company whose instance was down
    // over the weekend should get its Monday vacancy published late rather than never,
    // and a sweep that fires only on an exact match silently skips whatever it missed.
    public static bool IsDueToPublish(Vacancy vacancy, DateOnly today) =>
        vacancy.ScheduledPublishAt is DateOnly due
        && due <= today
        && vacancy.Status is VacancyStatus.Draft or VacancyStatus.Approved;

    // Past its closing date, with the company having asked for that to close it.
    //
    // Deliberately separate from Vacancies.HasExpired, which is a fact about the date.
    // This is a fact about the date *and* a setting, and only this one may change a
    // status — an expired vacancy whose company did not ask for auto-closing stays Open
    // and stops accepting applications, which is what HasExpired already says.
    public static bool IsDueToClose(Vacancy vacancy, DateOnly today) =>
        vacancy.AutoCloseOnExpiry
        && Vacancies.HasExpired(vacancy, today)
        && Vacancies.IsRecruiting(vacancy.Status);

    public static VacancyPostingRefusal CheckSchedule(
        DateOnly? scheduledPublishAt,
        DateOnly? expiryDate,
        DateOnly today)
    {
        if (scheduledPublishAt is not DateOnly publishOn)
        {
            return VacancyPostingRefusal.None;
        }

        // Today itself is allowed: "publish today" is a thing somebody means, and the
        // sweep picks it up within the hour.
        if (publishOn < today)
        {
            return VacancyPostingRefusal.PublishDateInThePast;
        }

        return expiryDate is DateOnly closesOn && closesOn < publishOn
            ? VacancyPostingRefusal.PublishDateAfterExpiry
            : VacancyPostingRefusal.None;
    }
}
