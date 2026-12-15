namespace Motee.Domain.Skills;

public sealed record SkillCatalogueSeed
{
    public required string Name { get; init; }

    public required SkillCategory Category { get; init; }

    public required string Description { get; init; }
}

// The catalogue a new company starts with.
//
// Seeded because the catalogue is load-bearing rather than decorative: a joiner's
// skills are matched against it and nothing else, so an empty one means no suggestions
// in the onboarding wizard, no match for anything they list, and a first impression
// that ends with "HR can add that for you". POST /skills exists but no screen calls it,
// so an empty catalogue does not fill itself either.
//
// Deliberately generic. Registration is before the setup wizard, so the company has not
// said what industry it is in — anything narrower than "work" would be a guess, and a
// wrong guess costs more than a short list, because somebody has to find and delete it.
//
// Country-neutral too. Data Protection is NDPR in Lagos and UK GDPR in London, and the
// skill is the same skill: knowing the rules that apply to you. The statute belongs in
// the policy, not in the name of a competency.
//
// Written as the tenant's own rows, not system ones. Rename them, retire them, add to
// them — a starting point is all this is meant to be.
public static class SkillCatalogueSeeds
{
    public static readonly IReadOnlyList<SkillCatalogueSeed> All =
    [
        // ── communication ───────────────────────────────────────────────────
        new()
        {
            Name = "Written Communication",
            Category = SkillCategory.Communication,
            Description = "Emails, reports and documentation that say what they mean.",
        },
        new()
        {
            Name = "Presentation & Public Speaking",
            Category = SkillCategory.Communication,
            Description = "Presenting to a room, a client or the board.",
        },
        new()
        {
            Name = "Active Listening",
            Category = SkillCategory.Communication,
            Description = "Hearing what was meant rather than waiting to reply.",
        },
        new()
        {
            Name = "Negotiation",
            Category = SkillCategory.Communication,
            Description = "Reaching terms both sides can live with.",
        },
        new()
        {
            Name = "Stakeholder Management",
            Category = SkillCategory.Communication,
            Description = "Keeping the people affected by the work informed and on side.",
        },
        new()
        {
            Name = "Customer Service",
            Category = SkillCategory.Communication,
            Description = "Handling customers and their complaints well.",
        },

        // ── leadership ──────────────────────────────────────────────────────
        new()
        {
            Name = "People Management",
            Category = SkillCategory.Leadership,
            Description = "Running a team day to day: workload, one-to-ones, wellbeing.",
        },
        new()
        {
            Name = "Coaching & Mentoring",
            Category = SkillCategory.Leadership,
            Description = "Developing somebody else's capability rather than doing it for them.",
        },
        new()
        {
            Name = "Delegation",
            Category = SkillCategory.Leadership,
            Description = "Handing work over with the context and authority to finish it.",
        },
        new()
        {
            Name = "Performance Management",
            Category = SkillCategory.Leadership,
            Description = "Setting expectations, reviewing against them and acting on the result.",
        },
        new()
        {
            Name = "Change Management",
            Category = SkillCategory.Leadership,
            Description = "Taking people through a change rather than announcing one.",
        },
        new()
        {
            Name = "Decision Making",
            Category = SkillCategory.Leadership,
            Description = "Deciding on incomplete information, and owning the decision.",
        },

        // ── technical ───────────────────────────────────────────────────────
        new()
        {
            Name = "Data Analysis",
            Category = SkillCategory.Technical,
            Description = "Turning numbers into something somebody can act on.",
        },
        new()
        {
            Name = "Report Writing",
            Category = SkillCategory.Technical,
            Description = "Assembling findings into a document that stands on its own.",
        },
        new()
        {
            Name = "Process Improvement",
            Category = SkillCategory.Technical,
            Description = "Finding the step that wastes the time, and removing it.",
        },
        new()
        {
            Name = "Project Management",
            Category = SkillCategory.Technical,
            Description = "Scope, schedule and delivery, with the trade-offs made openly.",
        },
        new()
        {
            Name = "Budgeting & Forecasting",
            Category = SkillCategory.Technical,
            Description = "Planning spend and saying early when it will not hold.",
        },
        new()
        {
            Name = "Quality Assurance",
            Category = SkillCategory.Technical,
            Description = "Checking the work against the standard before it leaves.",
        },

        // ── tools ───────────────────────────────────────────────────────────
        new()
        {
            Name = "Spreadsheets",
            Category = SkillCategory.Tools,
            Description = "Excel, Google Sheets: formulas, pivots, clean workbooks.",
        },
        new()
        {
            Name = "Word Processing",
            Category = SkillCategory.Tools,
            Description = "Word, Google Docs: formatting, templates, tracked changes.",
        },
        new()
        {
            Name = "Presentation Software",
            Category = SkillCategory.Tools,
            Description = "PowerPoint, Slides, Keynote.",
        },
        new()
        {
            Name = "Email & Calendar",
            Category = SkillCategory.Tools,
            Description = "Outlook, Gmail: keeping a mailbox and a diary under control.",
        },
        new()
        {
            Name = "Video Conferencing",
            Category = SkillCategory.Tools,
            Description = "Teams, Zoom, Meet: hosting as well as attending.",
        },
        new()
        {
            Name = "Collaboration Tools",
            Category = SkillCategory.Tools,
            Description = "Shared drives, chat and task boards.",
        },

        // ── domain ──────────────────────────────────────────────────────────
        new()
        {
            Name = "Regulatory Compliance",
            Category = SkillCategory.Domain,
            Description = "Knowing the rules the business works under, and working inside them.",
        },
        new()
        {
            Name = "Health & Safety",
            Category = SkillCategory.Domain,
            Description = "Keeping the workplace and the people in it safe.",
        },
        new()
        {
            Name = "Data Protection",
            Category = SkillCategory.Domain,
            Description = "Handling personal data lawfully and carefully.",
        },
        new()
        {
            Name = "Risk Management",
            Category = SkillCategory.Domain,
            Description = "Spotting what could go wrong early enough to do something.",
        },
    ];
}
