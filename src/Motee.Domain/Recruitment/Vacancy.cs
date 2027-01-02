using Motee.Domain.Common;
using Motee.Domain.Organisation;

namespace Motee.Domain.Recruitment;

// Where a vacancy is.
//
// Ten values, but they answer two different questions, and keeping that
// straight is what stops the badge lying. Draft, PendingApproval, Approved,
// OnHold, Closed and Cancelled are facts about the vacancy's own paperwork:
// somebody decided them, and a draft is a draft however many people have
// applied to it. Open, Interviewing, OfferStage and Filled are facts about the
// pipeline, and are re-derived from the candidates rather than set.
public enum VacancyStatus
{
    Draft,
    PendingApproval,
    Approved,

    // Published and taking applications.
    Open,

    // Somebody is in the interview stages.
    Interviewing,

    // Somebody is at offer.
    OfferStage,

    // Every opening has a hire in it.
    Filled,

    Closed,
    Cancelled,
    OnHold,
}

public enum HiringPriority
{
    Low,
    Medium,
    High,
    Urgent,
}

// Where a vacancy's job description came from.
//
// Written is the default and the state of every vacancy that existed before
// this was recorded, which is why it is first: a stored enum reads by name, but
// a row written by an older build has no value at all and takes the default.
public enum JobDescriptionSource
{
    Written,
    Template,
    Upload,
}

public class Vacancy : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // REQ-YYYY-NNNNN, issued when the vacancy is first published and never
    // reissued. Quoted in emails and to agencies, so two vacancies sharing one
    // is worse than a vacancy having none.
    public string? Reference { get; set; }

    public required string PositionTitle { get; set; }

    public Guid? DepartmentId { get; set; }

    // Which post on the establishment this recruits into.
    //
    // Null for a vacancy typed free-hand rather than raised against a post,
    // which is how most start. Set, it is what lets the establishment say
    // "two of these three seats are being hired for" instead of guessing from
    // the job title.
    public Guid? PositionId { get; set; }

    // Who owns the hire. A vacancy without one is a vacancy nobody is
    // answerable for, which is why publishing refuses without it.
    public Guid? HiringManagerId { get; set; }

    // Who the hire will report to, which is not always who owns the hiring.
    //
    // Separate because the two genuinely differ: a department head owns three
    // vacancies and each new starter reports to a different team lead. Kept
    // nullable because it is often unknown when the vacancy is drafted, and
    // because for most roles it really is the hiring manager.
    //
    // Worth having for a second reason: /convert sets HiringManagerId to
    // whoever raised the workforce request, and publishing only checks the
    // field is not null. Until this stage had a screen, nothing ever asked
    // whether that guess was right.
    public Guid? ReportingManagerId { get; set; }

    // Who runs the process day to day. Becomes the default owner of every
    // applicant, so candidates are not left in a shared inbox.
    public Guid? RecruiterId { get; set; }

    public Guid? HrBusinessPartnerId { get; set; }

    // The standing panel for this role, so an interview does not have to be
    // scheduled with an empty one.
    public List<Guid> InterviewPanel { get; set; } = [];

    public EmploymentType EmploymentType { get; set; }

    public VacancyStatus Status { get; set; } = VacancyStatus.Draft;

    public HiringPriority HiringPriority { get; set; } = HiringPriority.Medium;

    public string? Location { get; set; }

    // How many people this is funded for. The pipeline will not seat more hires
    // than this — Finance signed off a number, not an intention.
    public int Openings { get; set; } = 1;

    public decimal? SalaryMin { get; set; }

    public decimal? SalaryMax { get; set; }

    // The published band, which is what a candidate and an approver actually
    // read. Min and max are the numbers behind it, and a band is not derivable
    // from them: two roles on the same range can sit in different bands, and a
    // company that renames a band has not changed anybody's pay.
    public string? SalaryBandName { get; set; }

    public string? Currency { get; set; }

    public string? JobDescription { get; set; }

    // Where the description came from. Recorded because the three are not
    // interchangeable when somebody asks later why an advert said what it did:
    // a template is the company's own wording, an upload is a document
    // somebody attached, and written is whatever was typed into the box.
    public JobDescriptionSource JobDescriptionSource { get; set; }
        = JobDescriptionSource.Written;

    // Which template, when it came from one.
    //
    // Text rather than a uuid, and no foreign key: there is no job-description
    // template table here. The catalogue lives on the client and its ids are
    // slugs — "jd-generic-manager" — so a uuid column would reject every real
    // value the page sends. This records what the client used and nothing here
    // can resolve it. If templates ever become a record of their own, this is
    // the column that gets the key.
    public string? JobDescriptionTemplateId { get; set; }

    // The uploaded document, when it came from one. A real file reference, so
    // this one does have a key.
    public Guid? JobDescriptionFileId { get; set; }

    // How many months a fixed-term post runs for.
    //
    // Only meaningful for a post that ends — a permanent vacancy carrying a
    // length is a record that contradicts itself, and nothing downstream could
    // decide which half to believe, so writing one is refused rather than
    // quietly ignored.
    public int? DurationMonths { get; set; }

    public string? Qualifications { get; set; }

    public List<string> RequiredSkills { get; set; } = [];

    public DateOnly? TargetStartDate { get; set; }

    // After this, no more applications. Null for a vacancy left open until
    // somebody closes it.
    public DateOnly? ExpiryDate { get; set; }

    // Close the vacancy on its own once the closing date passes.
    //
    // Off by default, because the two are genuinely different wishes. A closing date on
    // its own means "stop taking applications" — the vacancy stays Open and
    // IsAcceptingApplications goes false, which is what a recruiter still working a
    // shortlist wants. This means "and mark it closed", which ends the recruitment.
    public bool AutoCloseOnExpiry { get; set; }

    // The day this should go live, or null to publish by hand.
    //
    // Kept after publishing rather than cleared, so the record says a role went out on
    // the date somebody chose rather than looking as though a human pressed the button.
    public DateOnly? ScheduledPublishAt { get; set; }

    // Why the last scheduled publish did not happen, or null if it has not failed.
    //
    // A scheduled publish runs the same checks a manual one does, so it can be refused
    // for a missing job description, a missing hiring manager, or an unapproved draft at
    // a company with a sign-off chain. The date is left in place and retried — those are
    // all fixable, and the date is still what HR asked for — but a retry that fails
    // silently every hour is indistinguishable from nothing being scheduled at all. This
    // is what lets the screen say which.
    public string? ScheduledPublishFailure { get; set; }

    // Whether staff may apply for it from the internal jobs board.
    //
    // A flag here rather than a separate posting record, which would be a second
    // description of the same vacancy — free to disagree with this one about the title,
    // the band or whether it is still open, and certain to the first time anybody edited
    // either.
    public bool OpenToInternalApplicants { get; set; }

    // Which pipeline stages this role uses. Applicants and Hired are always in
    // it; the middle three can be switched off for a role that does not
    // interview or does not make formal offers.
    public List<CandidateStage> Stages { get; set; } =
    [
        CandidateStage.Applicants,
        CandidateStage.Interview,
        CandidateStage.Interviewed,
        CandidateStage.Offer,
        CandidateStage.Hired,
    ];

    // ── what the workforce request authorised ───────────────────────────────
    //
    // Set only on a vacancy made by converting an approved request. The link
    // used to run one way: the request stored the vacancy's id, so from a
    // vacancy nobody could find the case that justified it — which is the
    // first thing asked when somebody queries the spend.
    public Guid? WorkforceRequestId { get; set; }

    // Carried from the request rather than left behind. Finance approved an
    // amount against a cost centre, and a vacancy that cannot say which is a
    // vacancy nobody can reconcile.
    public decimal? BudgetEstimate { get; set; }

    public string? Grade { get; set; }

    public string? CostCentreCode { get; set; }

    public Guid? BusinessUnitId { get; set; }

    // Why the headcount was asked for, as the request put it. A replacement for
    // a leaver is a different conversation from a new position, and the
    // distinction was being dropped at conversion.
    //
    // The request's own enum rather than a copy: two lists of the same four
    // values are two lists that drift, and the one on the request is the one
    // approvers read.
    public Workforce.HiringReason? HiringReason { get; set; }

    // The case the requester made, kept where HR can read it while writing the
    // advert. Deliberately not the job description: "we are behind on orders"
    // is an argument for hiring somebody, not a description of the job, and
    // publishing it as one is how it reached candidates.
    public string? InternalNote { get; set; }

    // The chain deciding whether this role may be advertised.
    //
    // Null for a vacancy nobody has submitted, and for one at a company with no
    // chain configured — which is approved on submission rather than parked in a
    // queue nobody owns, the same rule leave follows.
    public Guid? ApprovalInstanceId { get; set; }

    // What the advert says in public, as distinct from what the vacancy records. Null
    // until somebody writes one: a vacancy can be approved and filled internally without
    // ever being advertised.
    public JobAdvert? Advert { get; set; }

    // The questions an applicant is asked, in the order HR put them. Empty is ordinary —
    // the standard details are always asked, and a company that adds nothing of its own
    // gets name, email, phone and a CV.
    public List<ApplicationFormField> ApplicationForm { get; set; } = [];

    // Which job boards this role is advertised on. Ids from the client's own list, held
    // opaquely — see VacancyPostings.CheckSites for why they are not validated against a
    // vocabulary here.
    //
    // A record of where HR said they posted it, not an integration. Nothing in this
    // product talks to LinkedIn; what this answers is "where did this applicant come
    // from" and "which boards are worth paying for".
    public List<string> PostingPlatforms { get; set; } = [];

    // Named filters HR built off this role's own application form, applied on the stage
    // tabs. Stored with the form because a filter is only meaningful against it — see
    // VacancyPostings.CheckFilters.
    public List<VacancyFilterConstraint> FilterConstraints { get; set; } = [];

    // This role's own pipeline configuration: what each stage checks before somebody
    // enters it, and the two automatic behaviours.
    //
    // Deliberately holds no enabled flag. Which of the five stages this role runs is
    // Stages above, read through RecruitmentPipeline.StagesFor, and that stays the one
    // answer to the question — see the note at the top of RecruitmentFlow.cs.
    //
    // Empty means every stage is manual with no gates, which is what a role that has
    // never opened the flow builder should do.
    public List<FlowStage> Flow { get; set; } = [];

    // The careers link. Random, URL-safe, and stored in clear rather than hashed,
    // unlike an invitation token — this one is printed on LinkedIn and handed around, so
    // it is not a secret and the endpoint has to find a vacancy by it.
    //
    // It is still unguessable, because a draft vacancy must not be findable by walking
    // ids. Replacing it is what the reset endpoint does, and replacing it breaks every
    // copy already shared, which is the whole point of having one.
    //
    // Null until the link is first asked for.
    public string? PublicToken { get; set; }

    public Guid? CreatedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? PublishedAt { get; set; }

    public DateTimeOffset? ClosedAt { get; set; }
}

// REQ-2026-00124. Shaped like the expense reference and for the same reasons:
// per year so the number stays short and sortable, and parsed leniently so a
// hand-edited row cannot stop the next vacancy being published.
public static class VacancyReferences
{
    public const string Prefix = "REQ";

    public static string Format(int year, int sequence) =>
        $"{Prefix}-{year}-{sequence.ToString().PadLeft(5, '0')}";

    public static bool TrySequenceOf(string? reference, int year, out int sequence)
    {
        sequence = 0;

        string prefix = $"{Prefix}-{year}-";

        return reference is not null
            && reference.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(reference[prefix.Length..], out sequence);
    }
}

public static class Vacancies
{
    // What the badge should say, read from the pipeline rather than from a
    // field somebody has to remember to set.
    //
    // Only the four pipeline-driven statuses are re-derived. The rest describe
    // the vacancy's paperwork and are left exactly as decided — deriving a
    // draft from its applicants would mean a vacancy nobody published could
    // report itself as interviewing.
    public static VacancyStatus Derive(
        VacancyStatus current,
        int openings,
        IReadOnlyCollection<Candidate> candidates)
    {
        if (current is not (VacancyStatus.Open or VacancyStatus.Interviewing
            or VacancyStatus.OfferStage or VacancyStatus.Filled))
        {
            return current;
        }

        // A hire counts however they were flagged afterwards. Somebody rejected
        // after they started is an offboarding question, not a vacancy one.
        int hired = candidates.Count(
            candidate => candidate.Stage == CandidateStage.Hired);

        if (hired >= Math.Max(1, openings))
        {
            return VacancyStatus.Filled;
        }

        List<Candidate> live =
        [
            .. candidates.Where(candidate => candidate.Status == CandidateStatus.Active),
        ];

        if (live.Any(candidate => candidate.Stage == CandidateStage.Offer))
        {
            return VacancyStatus.OfferStage;
        }

        return live.Any(candidate => candidate.Stage
            is CandidateStage.Interview or CandidateStage.Interviewed)
            ? VacancyStatus.Interviewing
            : VacancyStatus.Open;
    }

    // Still published and still recruiting. Not the same as Open: a role being
    // interviewed for is very much a live vacancy, and a filled one is not.
    public static bool IsRecruiting(VacancyStatus status) =>
        status is VacancyStatus.Open or VacancyStatus.Interviewing
            or VacancyStatus.OfferStage;

    // Closed by its own expiry date rather than by a job. Derived for the same
    // reason an announcement's is: a date is the answer, and a sweep that has
    // not run yet would leave the vacancy taking applications it should refuse.
    public static bool HasExpired(Vacancy vacancy, DateOnly today) =>
        vacancy.ExpiryDate is DateOnly expiry && expiry < today;

    public static bool IsAcceptingApplications(Vacancy vacancy, DateOnly today) =>
        IsRecruiting(vacancy.Status) && !HasExpired(vacancy, today);

    // When the clock on a hire starts.
    //
    // The day the advert went out, or the day the role was raised where it never did: a
    // role filled internally or from a known candidate is still a role that took time to
    // fill, and measuring it from nothing would report nothing.
    public static DateTimeOffset StartedAt(Vacancy vacancy) =>
        vacancy.PublishedAt ?? vacancy.CreatedAt;

    // How long it took to fill: from the clock starting to the first offer somebody
    // accepted.
    //
    // Null until one has been, which is not zero — a role still out is a role with no
    // time-to-fill yet, and reporting zero would pull every company's average down
    // towards the roles it has not filled.
    //
    // Measured to the acceptance rather than to the start date, because a start date is
    // negotiated: a candidate who says yes in a fortnight and starts in three months
    // took a fortnight to find.
    public static int? DaysToFill(
        Vacancy vacancy,
        IReadOnlyCollection<CandidateOffer> offers)
    {
        DateTimeOffset? accepted = offers
            .Where(offer => offer.Status == OfferStatus.Accepted && offer.RespondedAt != null)
            .Min(offer => offer.RespondedAt);

        return accepted is DateTimeOffset yes ? WholeDays(StartedAt(vacancy), yes) : null;
    }

    // How long it took to get an offer out, which is the half of the figure a recruiter
    // can actually act on — the rest is the candidate deciding.
    public static int? DaysToFirstOffer(
        Vacancy vacancy,
        IReadOnlyCollection<CandidateOffer> offers)
    {
        DateTimeOffset? sent = offers.Count == 0
            ? null
            : offers.Min(offer => offer.SentAt);

        return sent is DateTimeOffset out_ ? WholeDays(StartedAt(vacancy), out_) : null;
    }

    // How long it has been open: to the day it closed, or to today while it is still
    // running. Always an answer, so a role with no hire yet still reports its age.
    public static int DaysOpen(Vacancy vacancy, DateTimeOffset now) =>
        WholeDays(StartedAt(vacancy), vacancy.ClosedAt ?? now);

    // Never negative. A record whose dates are the wrong way round is a data problem,
    // and a figure of -4 days to fill is a worse way to report it than zero.
    private static int WholeDays(DateTimeOffset from, DateTimeOffset to) =>
        Math.Max(0, (int)(to.Date - from.Date).TotalDays);
}
