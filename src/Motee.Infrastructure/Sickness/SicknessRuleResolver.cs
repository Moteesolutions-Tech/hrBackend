using Microsoft.EntityFrameworkCore;
using Motee.Domain.Sickness;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Sickness;

// The few scheme settings that govern a sickness *record* rather than its pay.
//
// Separate from SicknessEntitlementReader on purpose. That answers "what is Ada entitled
// to", which costs the employee's schedule, their employment type, their probation, the
// public holidays and a walk over their absence history — per employee. These three
// settings need the enrolment and the scheme and nothing else, and the record list reads
// them for a whole page at a time. Routing a list through the entitlement reader would
// turn one screen into several queries per row.
internal sealed record SicknessRules
{
    public required RtwInterviewRule Interview { get; init; }

    public required int InterviewAfterDays { get; init; }

    public required int SelfCertDays { get; init; }

    // Continuous days before an occupational health referral is suggested. Null means
    // nobody set one, which the health module reads as its statutory four weeks; zero
    // means never, which is the scheme field's own documented meaning.
    public int? OhThresholdDays { get; init; }

    // Who hears when somebody is reported sick, and who hears when they are back.
    // Role tokens as the scheme builder's picker saved them — NotifyAudience says what
    // each one means.
    public IReadOnlyList<string> NotifyOnSick { get; init; } = [];

    public IReadOnlyList<string> NotifyOnReturn { get; init; } = [];

    // What applies to somebody on no scheme, which in practice is everybody: there is
    // no sickness scheme seeder, so until a company builds one in the scheme builder
    // there are no sickness schemes to be enrolled on at all.
    //
    // These are the values the service held as constants before schemes were wired in,
    // kept exactly, because anything else would change the behaviour of every existing
    // company as a side effect of reading a setting. An interview on every absence is
    // also the safer way to be wrong — the alternative is quietly dropping a
    // safeguarding conversation.
    public static readonly SicknessRules Statutory = new()
    {
        Interview = RtwInterviewRule.Always,
        InterviewAfterDays = 1,

        // UK self-certification: seven calendar days, a fit note after that.
        SelfCertDays = 7,

        // Deferred to OhStages.ReferralThresholdDays rather than repeated here. Two
        // copies of four weeks is one of them going stale.
        OhThresholdDays = null,

        // The manager and HR, which is both what the client does when it finds no
        // scheme — its check reads `!scheme || scheme.notifyOnSick.includes(...)`, so
        // no scheme means tell them — and what its own seeded schemes default to.
        // Silence would be the other candidate and it is the wrong one: an absence
        // nobody is told about is the failure this feature exists to fix.
        NotifyOnSick = ["line_manager", "hr_contact"],
        NotifyOnReturn = ["line_manager", "hr_contact"],
    };

    public static SicknessRules Of(SicknessScheme scheme) => new()
    {
        // Two enums for one idea — the scheme calls it ReturnToWorkTrigger and the record
        // calls it RtwInterviewRule — so they are mapped rather than merged. Merging them
        // would change the wire shape of both the scheme endpoints and the record ones,
        // which is a bigger change than this is, and the record's enum is the one the
        // domain rule already takes.
        Interview = scheme.ReturnToWork switch
        {
            ReturnToWorkTrigger.AfterDays => RtwInterviewRule.AfterDays,
            ReturnToWorkTrigger.Never => RtwInterviewRule.Never,
            _ => RtwInterviewRule.Always,
        },

        // At least one, because AfterDays with a threshold of zero would mean "after no
        // days", which is Always written confusingly. A company that means Always has
        // Always to choose.
        InterviewAfterDays = Math.Max(1, scheme.ReturnToWorkAfterDays),

        // Zero means nothing was set rather than "no self-certification at all", so it
        // falls back. A scheme saved before this field existed reads as zero.
        SelfCertDays = scheme.SelfCertDays > 0 ? scheme.SelfCertDays : Statutory.SelfCertDays,

        // Passed through as stored, zero included, because here zero has a meaning —
        // the field's comment says never refer automatically, and the builder's input
        // has min=1 so the screen cannot produce one by accident. The opposite
        // treatment to SelfCertDays above, deliberately: that field has no way to say
        // "never", this one does.
        OhThresholdDays = scheme.OccupationalHealthAfterDays,

        // Taken as saved, empty included. An empty picker is a company saying "tell
        // nobody", which is a choice they are entitled to make — unlike the no-scheme
        // case above, where nobody has chosen anything.
        NotifyOnSick = [.. scheme.NotifyOnSick],
        NotifyOnReturn = [.. scheme.NotifyOnReturn],
    };
}

// The rules for a set of employees, each resolved at whichever day is asked about —
// because an enrolment has a date range and a record from March is governed by the scheme
// in force in March, not the one in force now.
internal sealed class SicknessRuleSet
{
    private readonly IReadOnlyDictionary<Guid, List<SicknessSchemeEnrolment>> _enrolments;

    private readonly IReadOnlyDictionary<Guid, SicknessScheme> _schemes;

    internal SicknessRuleSet(
        IReadOnlyDictionary<Guid, List<SicknessSchemeEnrolment>> enrolments,
        IReadOnlyDictionary<Guid, SicknessScheme> schemes)
    {
        _enrolments = enrolments;
        _schemes = schemes;
    }

    public static SicknessRuleSet Empty { get; } = new(
        new Dictionary<Guid, List<SicknessSchemeEnrolment>>(),
        new Dictionary<Guid, SicknessScheme>());

    public SicknessRules On(Guid employeeId, DateOnly on)
    {
        if (!_enrolments.TryGetValue(employeeId, out List<SicknessSchemeEnrolment>? theirs))
        {
            return SicknessRules.Statutory;
        }

        if (SicknessSchemes.CoveringOn(theirs, on) is not SicknessSchemeEnrolment covering)
        {
            return SicknessRules.Statutory;
        }

        // A scheme that no longer exists falls back rather than throwing. The enrolment
        // outliving its scheme is a deletion race, and a 500 on the absence list is a
        // worse answer than the statutory default.
        return _schemes.TryGetValue(covering.SchemeId, out SicknessScheme? scheme)
            ? SicknessRules.Of(scheme)
            : SicknessRules.Statutory;
    }
}

internal sealed class SicknessRuleResolver(MoteeDbContext dbContext)
{
    public async Task<SicknessRules> ForAsync(
        Guid employeeId,
        DateOnly on,
        CancellationToken cancellationToken = default) =>
        (await ForAsync([employeeId], cancellationToken)).On(employeeId, on);

    // Two queries for any number of employees. Archived schemes are included, as they are
    // in the entitlement reader and for the same reason: somebody still enrolled on one
    // is still governed by its terms until they are moved off it.
    public async Task<SicknessRuleSet> ForAsync(
        IReadOnlyCollection<Guid> employeeIds,
        CancellationToken cancellationToken = default)
    {
        if (employeeIds.Count == 0)
        {
            return SicknessRuleSet.Empty;
        }

        List<SicknessSchemeEnrolment> enrolments = await dbContext.SicknessSchemeEnrolments
            .AsNoTracking()
            .Where(enrolment => employeeIds.Contains(enrolment.EmployeeId))
            .ToListAsync(cancellationToken);

        if (enrolments.Count == 0)
        {
            return SicknessRuleSet.Empty;
        }

        List<Guid> schemeIds = [.. enrolments.Select(enrolment => enrolment.SchemeId).Distinct()];

        List<SicknessScheme> schemes = await dbContext.SicknessSchemes
            .AsNoTracking()
            .Where(scheme => schemeIds.Contains(scheme.Id))
            .ToListAsync(cancellationToken);

        return new SicknessRuleSet(
            enrolments
                .GroupBy(enrolment => enrolment.EmployeeId)
                .ToDictionary(group => group.Key, group => group.ToList()),
            schemes.ToDictionary(scheme => scheme.Id));
    }
}
