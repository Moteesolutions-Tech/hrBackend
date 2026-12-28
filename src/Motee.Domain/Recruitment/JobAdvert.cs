using Motee.Domain.Employees;

namespace Motee.Domain.Recruitment;

// The period a band is quoted in — schema.org baseSalary.unitText.
public enum PayPeriod
{
    Hour,
    Day,
    Week,
    Month,
    Year,
}

// Seniority, in LinkedIn's experienceLevel vocabulary. Theirs rather than one of our own
// because the value is posted to them verbatim; a private list would need a mapping that
// drifts.
public enum ExperienceLevel
{
    Internship,
    Entry,
    Associate,
    MidSenior,
    Director,
    Executive,
}

// Highest qualification required — schema.org educationRequirements.
public enum EducationLevel
{
    None,
    Secondary,
    Diploma,
    Bachelor,
    Master,
    Doctorate,
}

// How somebody applies from an external board. Internal means the board links back to the
// company's own careers page, which is what schema.org directApply asserts.
public enum ApplyMode
{
    Internal,
    ExternalUrl,
    Email,
}

// A structured address.
//
// The parts, not one free-text string: Google for Jobs requires addressLocality and
// addressCountry, and Indeed and LinkedIn both key their location search off discrete
// city and region fields. Vacancy.Location stays beside this as the one line a human
// reads; this is what a board is given.
public sealed record JobLocation
{
    public string? StreetAddress { get; init; }

    public string? City { get; init; }

    public string? Region { get; init; }

    public string? PostalCode { get; init; }

    // ISO 3166-1 name or code.
    public string? Country { get; init; }
}

public sealed record ApplyMethod
{
    public ApplyMode Mode { get; init; } = ApplyMode.Internal;

    public string? Url { get; init; }

    public string? Email { get; init; }
}

// The advert, as distinct from the vacancy.
//
// A vacancy is what the company decided to hire; an advert is what it says in public, and
// the two carry different fields for different readers. The responsibilities, the
// benefits and the EEO statement belong to the advert because nobody internal needs them
// to approve a headcount — and the internal note, which is on the vacancy, must never
// reach this.
//
// Held as one jsonb column rather than two dozen nullable ones: nothing filters on any of
// it in SQL, it is read whole with its vacancy, and a board integration that gains a
// field should not need a migration.
public sealed record JobAdvert
{
    public WorkMode WorkMode { get; init; } = WorkMode.Onsite;

    // First entry is the primary location; the rest are alternates.
    public IReadOnlyList<JobLocation> Locations { get; init; } = [];

    // ISO 4217.
    public string? SalaryCurrency { get; init; }

    public PayPeriod PayPeriod { get; init; } = PayPeriod.Year;

    // Publish the band on the advert. False keeps an internal band internal, and the
    // public read leaves the figures out entirely rather than sending them and trusting a
    // client not to render them.
    public bool PublishSalary { get; init; }

    public ApplyMethod Apply { get; init; } = new();

    // What the person will do, kept apart from the general description.
    public string? Responsibilities { get; init; }

    public string? Benefits { get; init; }

    public ExperienceLevel? ExperienceLevel { get; init; }

    public int? MinYearsExperience { get; init; }

    public EducationLevel? EducationLevel { get; init; }

    // Free-text job family — LinkedIn jobFunctions.
    public string? JobFunction { get; init; }

    // The role's industry, which need not match the company's own.
    public string? Industry { get; init; }

    public bool? VisaSponsorship { get; init; }

    public string? WorkingHours { get; init; }

    public int? ContractMonths { get; init; }

    public string? EeoStatement { get; init; }
}
