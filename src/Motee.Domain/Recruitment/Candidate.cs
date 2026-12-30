using Motee.Domain.Common;

namespace Motee.Domain.Recruitment;

// The pipeline, as five linear steps with no sidings.
//
// Applicants is the entry and Hired the terminal; the middle three can be
// switched off per role. Deliberately a closed set rather than tenant-defined
// stages: the gates below are rules about what must have been recorded before
// somebody moves on, and a stage nobody has written a rule for is a stage
// anybody can be waved through.
public enum CandidateStage
{
    Applicants,

    // Scheduled for an interview, not yet rated.
    Interview,

    // Met and scored. Reached only by recording a scorecard, which is what
    // stops somebody arriving at an offer with no evidence behind them.
    Interviewed,

    Offer,

    Hired,
}

// Whether they are still in the running. Rejection is a status rather than a
// stage, so a rejected candidate keeps the stage they got to — "rejected at
// offer" and "rejected on sight" are different facts about the same process,
// and collapsing them loses the funnel.
public enum CandidateStatus
{
    Active,
    Rejected,

    // They pulled out. Distinct from Rejected by whose decision it was, which is the
    // whole point: a funnel that counts somebody who took another job as a rejection
    // tells the hiring team their own screening is worse than it is.
    //
    // Added when internal applications were found to withdraw one-way. Pulling out set
    // the application to Withdrawn and never touched the candidate, so the shortlist
    // kept somebody who had already gone, and the hiring team went on arranging
    // interviews for them.
    Withdrawn,
}

public class Candidate : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid VacancyId { get; set; }

    public required string FirstName { get; set; }

    public required string LastName { get; set; }

    public required string Email { get; set; }

    public string? Phone { get; set; }

    // Free text, not an enum. Companies source from boards we have never heard
    // of, and a fixed list would need a release to accept one.
    public string? Source { get; set; }

    public CandidateStage Stage { get; set; } = CandidateStage.Applicants;

    public CandidateStatus Status { get; set; } = CandidateStatus.Active;

    public List<string> Skills { get; set; } = [];

    // The evaluation score, 1 to 5, as whoever interviewed them judged it. Shown as
    // stars and counted into a distribution, which is why it is a number rather than
    // free text — "strong hire" and "4" cannot be charted together.
    //
    // Null until somebody scores them, and that is not zero: a candidate nobody has
    // assessed yet would otherwise sit at the bottom of every ranking, which is the
    // opposite of the truth for a new application.
    public int? Rating { get; set; }

    public string? ExperienceSummary { get; set; }

    public string? Notes { get; set; }

    public string? LinkedIn { get; set; }

    public Guid? CvFileId { get; set; }

    public Guid? CoverLetterFileId { get; set; }

    // Who is chasing this person. Without an owner a pipeline is a shared
    // inbox, and "who is following up with Chidi?" has no answer. Defaults to
    // the vacancy's recruiter.
    public Guid? OwnerEmployeeId { get; set; }

    // The employee record created from this hire, closing the applicant →
    // offer → hired → onboarding → employee chain.
    public Guid? CreatedEmployeeId { get; set; }

    public string? RejectionReason { get; set; }

    public DateTimeOffset? RejectedAt { get; set; }

    // What they answered on the company's own questions, with each question as it stood
    // when they answered it.
    //
    // On the candidate rather than in a table of its own: the answers are read with the
    // applicant and never queried across, and a shortlist screen that had to join to
    // render a card would join for every row.
    public List<ApplicationAnswer> Answers { get; set; } = [];

    // How far they have got through each stage's gate: quiz sent, scored, passed.
    //
    // Keyed by stage because a role may test at two of them, and "they passed" is not a
    // fact about the candidate on its own. A stage missing from here is a gate that has
    // not been run, which is a queue to work through — distinct from one that ran and
    // failed, which is a decision somebody made.
    //
    // Stored with the candidate for the same reason the answers are: read with the
    // applicant, never queried across.
    public Dictionary<CandidateStage, CandidateGateProgress> GateProgress { get; set; } = [];

    public DateTimeOffset AppliedAt { get; set; }

    // When they last moved. Read as "how long have they sat here", which is the
    // number that tells somebody a candidate has gone quiet.
    public DateTimeOffset UpdatedAt { get; set; }

    public string FullName => $"{FirstName} {LastName}";
}

public static class Candidates
{
    // How long they have been where they are, in whole days.
    public static int DaysInStage(Candidate candidate, DateTimeOffset now) =>
        Math.Max(0, (int)(now - candidate.UpdatedAt).TotalDays);

    // Whether the hiring team may still act on them.
    //
    // Written once rather than as `status == Rejected` in six places, which is how
    // Withdrawn would have been missed by five of them: every guard that meant "not in
    // the running" was spelled as the one status that existed when it was written.
    public static bool IsOutOfTheRunning(CandidateStatus status) =>
        status is CandidateStatus.Rejected or CandidateStatus.Withdrawn;
}
