namespace Motee.Domain.Offboarding;

// Which leavers have to hand over before they go.
//
// The browser decided this by looking for words like "manager" and "engineer" in the job
// title, against two regular expressions compiled into the client. Nobody could see the
// rule, nobody could change it, and a company whose titles do not read like that — "Site
// Agent", "Charge Hand" — got no handover on anybody while a company that calls
// everybody an engineer got one on everybody.
//
// Now the company's own list, on the settings screen beside the other rules the product
// applies. HR can still turn one exit's handover on or off by hand afterwards, because
// any rule written in advance has an exception somebody has to make at the time.
public sealed record HandoverPolicy
{
    // Everybody hands over, whatever they did. Some companies genuinely work this way and
    // it is simpler to say than to list every grade.
    public bool EveryLeaver { get; init; }

    // Grades whose holders hand over, matched whole and case-insensitively. Grade is free
    // text on the employee record, so whole-value rather than substring: "M3" must not
    // match "M30".
    public IReadOnlyList<string> Grades { get; init; } = [];

    // Words to look for in the job title, matched anywhere in it and case-insensitively —
    // "engineer" catches "Senior Engineer" and "Engineering Manager".
    //
    // Defaulted to the list the browser had compiled in, so the day this becomes settable
    // is not also the day every company's handover requirement changes underneath them.
    // Clearing it is how a company says "go by grade instead".
    public IReadOnlyList<string> JobTitleWords { get; init; } = DefaultJobTitleWords;

    public static readonly IReadOnlyList<string> DefaultJobTitleWords =
    [
        // Leadership.
        "manager", "head", "director", "lead", "chief", "supervisor", "principal",
        "vp", "president",

        // Specialist — the person whose work nobody else has ever done.
        "engineer", "architect", "developer", "specialist", "analyst", "scientist",
        "consultant", "accountant", "counsel", "lawyer", "actuar", "senior",
    ];

    // Whether this leaver hands over. Asked once, when the exit starts, and stored on the
    // exit — so changing the rule governs the exits opened after it and never reaches
    // back into one already in flight, where a gate appearing from nowhere would strand
    // somebody whose last day is Friday.
    public bool Applies(string? jobTitle, string? grade)
    {
        if (EveryLeaver)
        {
            return true;
        }

        if (grade is not null && Grades.Any(
            candidate => string.Equals(candidate, grade.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return jobTitle is not null && JobTitleWords.Any(
            word => jobTitle.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    // What a company may save. Not a validation rule so much as a guard on a jsonb column
    // that the settings screen writes: a list of five thousand words is not a policy, and
    // it would be read on every exit.
    public const int MaxRules = 50;

    public const int MaxRuleLength = 60;

    // Trimmed, emptied of blanks and deduplicated, so a list typed twice over does not
    // grow and "Manager " and "manager" are one rule.
    public static IReadOnlyList<string> Tidied(IReadOnlyList<string>? rules)
    {
        if (rules is null)
        {
            return [];
        }

        List<string> tidy = [];

        foreach (string rule in rules)
        {
            string trimmed = rule.Trim();

            if (trimmed.Length == 0
                || tidy.Any(kept => string.Equals(kept, trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            tidy.Add(trimmed);
        }

        return tidy;
    }

    public static bool IsSayable(IReadOnlyList<string> rules) =>
        rules.Count <= MaxRules && rules.All(rule => rule.Length <= MaxRuleLength);
}
