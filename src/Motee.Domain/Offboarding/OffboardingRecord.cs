using Motee.Domain.Common;

namespace Motee.Domain.Offboarding;

// One person leaving, and everything that had to happen because of it.
//
// Separate from the employee row rather than a set of columns on it: an exit has its own
// decisions, its own approvals and its own history, and a withdrawn one has to leave a
// record behind. Columns on the employee would be overwritten the next time somebody
// resigned, which is exactly when you want the first one still readable.
public class OffboardingRecord : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    public required OffboardingStatus Status { get; set; }

    public required ExitReason ExitReason { get; set; }

    // The date they actually stop working, which is not the date the record was made and
    // not the date it completes. Payroll and access both key off this one.
    public required DateOnly LastWorkingDate { get; set; }

    public string? Notes { get; set; }

    public Guid? InitiatedByUserId { get; set; }

    public required DateTimeOffset InitiatedAt { get; set; }

    // Who decided, and when. Kept per decision rather than as one "changed by", because
    // the person who approves an exit and the person who later withdraws it are
    // routinely different, and both need to be answerable for their own act.
    public Guid? DecidedByUserId { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }

    // Required when disapproving. An exit refused without a reason is a decision nobody
    // can defend later.
    public string? DecisionReason { get; set; }

    // The chain deciding this exit, where the company has one. Null means there is none
    // configured, and the single approval on the record stands — a resignation has
    // already happened, so refusing to record it because nobody built a chain helps
    // nobody. That is the opposite of the salary rule, deliberately.
    //
    // No foreign key to approval_instances, matching sickness and salary: the engine owns
    // that table's lifecycle and may prune settled instances, and a reference would
    // either block the prune or cascade away the link on a record still perfectly valid.
    public Guid? ApprovalInstanceId { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public DateTimeOffset? ReactivatedAt { get; set; }

    public Guid? ReactivatedByUserId { get; set; }

    // The moment their sessions were revoked. Distinct from the clearance item of the
    // same name: one is a tick a person makes, this is when the system actually did it.
    public DateTimeOffset? SystemAccessRevokedAt { get; set; }

    // Scheduling and holding an exit interview are different events, and HR chase the
    // gap between them.
    public DateTimeOffset? ExitInterviewScheduledAt { get; set; }

    // Who is holding it. Not derivable from anything else on the record: an exit
    // interview is deliberately not run by the person's own manager, which is
    // the one name the record already has.
    public Guid? ExitInterviewerEmployeeId { get; set; }

    public DateTimeOffset? ExitInterviewCompletedAt { get; set; }

    public string? ExitInterviewNotes { get; set; }

    // Whether the leaver would recommend the company as a place to work — the one
    // question from an exit interview that is worth counting rather than reading.
    //
    // Three states, so nullable rather than a bool defaulting to false: not asked yet,
    // said yes, said no. Collapsing "not asked" into "no" would turn every interview
    // still to be held into a bad review, and the figure people look at is the share of
    // leavers who said yes.
    public bool? ExitInterviewWouldRecommend { get; set; }

    public DateTimeOffset? ExitDocumentsGeneratedAt { get; set; }

    // Whether the company would have this person back. The employer's side of the
    // question above, and a different one: somebody can leave on good terms and still
    // not be welcome back in the role they held.
    //
    // Three states for the same reason as the recommendation — not decided, yes, no —
    // because a default of false marks every leaver nobody has got round to assessing
    // as barred, and the list recruitment reads is the barred one.
    public bool? RehireEligible { get; set; }

    // Why. Required when the answer is no, by the same rule as DecisionReason: a leaver
    // shut out of every future vacancy with no stated reason is a decision nobody can
    // defend when it is challenged, and it will be.
    public string? RehireNote { get; set; }

    // Who decided and when, kept per decision like the approval above. HR's own
    // register is read by several people and this is the field with consequences.
    public Guid? RehireDecidedByUserId { get; set; }

    public DateTimeOffset? RehireDecidedAt { get; set; }

    public required DateTimeOffset UpdatedAt { get; set; }
}

// One thing that has to be handed back, signed off or done before someone goes.
//
// A row per item rather than a JSON blob on the record: each carries who completed it
// and when, and "who signed off the laptop return" is a question asked months later,
// after the person who did it has themselves left.
public class OffboardingClearanceItem : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid OffboardingRecordId { get; set; }

    public required string Label { get; set; }

    // Which team owns it — HR, IT, Finance, Manager, Employee. A string rather than an
    // enum because tenants add their own, and a fixed list would need a release to
    // accommodate a company that has a Fleet team.
    public required string Department { get; set; }

    // Ordering as presented, so a checklist reads in the sequence it should be worked.
    public required int Sequence { get; set; }

    public bool Completed { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public Guid? CompletedByUserId { get; set; }

    public string? Notes { get; set; }
}

// The list every leaver starts with. Tenant-editable later; fixed now, because a
// configurable checklist nobody has configured is an empty one.
public static class DefaultClearance
{
    // Named because two of them are also stamps on the record. Recording the interview
    // and ticking its step are one fact, and the service matches the step by this label.
    public const string ExitInterview = "Exit interview";

    public const string RevokeSystemAccess = "Revoke system access";

    public static readonly IReadOnlyList<(string Label, string Department)> Items =
    [
        ("Acknowledge resignation", "HR"),
        ("Handover document", "Employee"),
        ("Knowledge transfer meeting", "Manager"),
        ("Return company laptop & badge", "Employee"),
        (RevokeSystemAccess, "IT"),
        (ExitInterview, "HR"),
        ("Final-pay processed", "Finance"),
    ];
}
