using Motee.Domain.Common;

namespace Motee.Domain.Approvals;

// The reusable definition: "an onboarding goes to the line manager, then to the
// department head". Owned by the tenant, because who signs off what is a company's own
// arrangement rather than something the product decides for them.
public class ApprovalTemplate : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // Which category this chain approves — "onboarding", "leave_request". A string so a
    // tenant can add a category we never shipped.
    public required string DocumentType { get; set; }

    public required string Name { get; set; }

    public string? Description { get; set; }

    // Used when a module starts an approval without naming a template. One default per
    // document type, enforced on write.
    public bool IsDefault { get; set; }

    // Seeded by us versus built by the tenant. System templates can be copied and
    // deactivated but not edited, so a company cannot quietly change the meaning of one
    // and leave older instances referring to something that no longer matches.
    public bool IsSystem { get; set; }

    public bool IsActive { get; set; } = true;

    // Owned rather than a foreign key: three columns on this row, with no meaning apart
    // from the template they belong to.
    public AttachmentRules Attachments { get; set; } = AttachmentRules.None;

    public required DateTimeOffset CreatedAt { get; set; }

    public required DateTimeOffset UpdatedAt { get; set; }

    public Guid? UpdatedByUserId { get; set; }
}

// What a chain expects to be shown before anybody decides.
//
// A rule of the workflow rather than of a step: whoever submits attaches the evidence
// once, and every approver down the chain reads the same thing. Asking per step would
// mean the second approver seeing a different set from the first.
public sealed record AttachmentRules
{
    public static readonly AttachmentRules None = new();

    public bool Allowed { get; init; }

    // Implies Allowed. Kept as two flags rather than one three-state field because that
    // is how the form reads — a checkbox to permit, a second to insist.
    public bool Required { get; init; }

    // What to attach, in the submitter's words: "Fit note for absences over 7 days".
    // Without it "attachment required" tells somebody they are missing something but not
    // what, which is how a required field becomes a guess.
    public string? Note { get; init; }

    public bool Permits => Allowed || Required;
}

public class ApprovalTemplateStep : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid TemplateId { get; set; }

    // The position in the chain, contiguous from zero. Rewritten on save rather than
    // trusted from the client: gaps and duplicates make "the next step" ambiguous.
    //
    // Named Sequence rather than Order because "order" is reserved in SQL — a column
    // called that has to be quoted in every statement that touches it, for ever.
    public required int Sequence { get; set; }

    // The unit of work, as the approver sees it: "Verify right to work".
    public required string Label { get; set; }

    public required ApproverResolver Approver { get; set; }

    // Which access level answers this step, for Role steps only. Null for the positional
    // rules, which need no argument — "the line manager" is complete on its own.
    public Guid? RoleId { get; set; }

    // A step that cannot be resolved to a person is skipped rather than blocking, when
    // it is optional. A required one stops the chain and says why.
    public bool Required { get; set; } = true;

    // Whether approving this step needs a drawn signature as well as a decision.
    //
    // Off by default, because most steps are a judgement rather than an execution: a
    // line manager agreeing to a laptop is a click. It is the steps that stand in for
    // putting a name to something — a contract countersigned, a disciplinary outcome
    // recorded — where the signature is the point, and where approving without one
    // would leave the record unable to say who committed to it.
    public bool RequiresSignature { get; set; }
}

// One run of a template against one thing — this employee's onboarding, that leave
// request.
//
// The template is snapshotted into the steps below rather than referenced live. An admin
// editing a template must not change an approval already in flight: an approval that
// grows a step halfway through is one nobody can account for afterwards.
public class ApprovalInstance : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid TemplateId { get; set; }

    public required string DocumentType { get; set; }

    // What is being approved, by the module that started it. Deliberately loose: the
    // engine does not know what an onboarding record is, and should not have to.
    public required string SubjectType { get; set; }

    public required Guid SubjectId { get; set; }

    // What the request is, in the words of the module that started it. Stored because
    // the engine cannot derive it: it does not know what an onboarding record is, and
    // the alternative is a register with a row per submission and no column saying what
    // the submission is for.
    //
    // Snapshotted rather than read through to the subject, which matters when the
    // subject moves. A leave request amended from five days to three keeps the summary
    // the approver was shown, so the decision and what it was made about agree.
    public string? Title { get; set; }

    public string? Summary { get; set; }

    // The fields somebody filled in, for a request raised from the intake form.
    //
    // On the instance because for an intake request the approval *is* the record: there
    // is no promotion row waiting to be approved, so there is nowhere else for the
    // values to live. Empty for every module-driven chain, which has its own table.
    //
    // jsonb, read whole and written whole. Never queried by its parts — the register
    // filters on status, type, requester and date, and nothing searches inside a field
    // map. Validated against ApprovalIntake's schema on the way in, so what is stored
    // is only what the type asked for.
    public IReadOnlyDictionary<string, string?> IntakeValues { get; set; } =
        new Dictionary<string, string?>();

    public required ApprovalStatus Status { get; set; }

    // Whose approval this is. Usually an employee, so the resolvers have somewhere to
    // start: the line manager of whom, the head of which department.
    public Guid? SubjectEmployeeId { get; set; }

    public Guid? SubmittedByUserId { get; set; }

    public DateTimeOffset? SubmittedAt { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }

    // How many times it has been through. A document returned three times is a fact
    // worth having on the row rather than counted from the event log every time.
    public int Round { get; set; } = 1;

    public required DateTimeOffset CreatedAt { get; set; }

    public required DateTimeOffset UpdatedAt { get; set; }
}

public class ApprovalStepInstance : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid InstanceId { get; set; }

    // Kept so a decision can still be traced to the template step it came from, even
    // after the template has moved on.
    public Guid TemplateStepId { get; set; }

    public required int Sequence { get; set; }

    // Copied from the template at submission, not read through. This is the snapshot:
    // the label and the rule as they were when the person was asked.
    public required string Label { get; set; }

    public required ApproverResolver Approver { get; set; }

    // The rule's argument, snapshotted beside the rule itself — which access level this
    // step asks for. Set for every Role step whether or not anybody was found, because
    // it is the question; ResolvedRoleId below is the answer.
    //
    // Keeping the two apart is what lets a stuck step be asked again later. Without it a
    // role step that resolved to nobody would have forgotten which role it wanted.
    public Guid? RoleId { get; set; }

    public bool Required { get; set; }

    // Snapshotted with the rest of the step, so an admin turning the requirement on
    // does not retrospectively invalidate an approval already given without one.
    public bool RequiresSignature { get; set; }

    // Who it actually landed on, worked out at submission. Null when nobody could be
    // found — an employee with no manager recorded, a department with no head — and also
    // null for role steps, which land on a queue rather than on a person.
    public Guid? ResolvedEmployeeId { get; set; }

    public Guid? ResolvedUserId { get; set; }

    // The queue this step actually landed on — set only when the level exists, is active
    // and somebody holds it. Null alongside a SkippedReason when it did not, which is how
    // "waiting on HR" and "HR has nobody in it" stay distinguishable.
    //
    // Who holds that level is still read live at decision time, so the queue follows the
    // people actually in the job.
    public Guid? ResolvedRoleId { get; set; }

    public required ApprovalStepStatus Status { get; set; }

    public Guid? DecidedByUserId { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }

    public string? Note { get; set; }

    // The reviewer's signature, where the chain asked for one.
    //
    // On the step rather than on the run, because that is what it attests: this person
    // decided this step. A signature hung on the instance would belong to the request
    // as a whole, which is not a thing anybody signs.
    public Guid? SignatureFileId { get; set; }

    // Why it was passed over, when it was. "on_leave" arrives with phase 3;
    // "unresolved" is the phase 1 case of nobody to ask.
    public string? SkippedReason { get; set; }

    // Set when a delegation redirected this step. The resolved approver is the delegate;
    // this says who it would have been, and why it was not.
    //
    // On the step rather than looked up from the delegation later, because delegations
    // expire and get deleted — and the decision has to keep explaining itself after the
    // arrangement that caused it has gone.
    public StepDelegation? Delegation { get; set; }
}

// Everything that happened, in order. The instance says where it got to; this says how
// it got there, which is the half an auditor asks for.
public class ApprovalEvent : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid InstanceId { get; set; }

    public required string Type { get; set; }

    public int? StepOrder { get; set; }

    public Guid? ActorUserId { get; set; }

    // Copied, not joined — a deleted or renamed user must not erase who approved
    // something two years ago.
    public string? ActorName { get; set; }

    public string? Note { get; set; }

    public required DateTimeOffset At { get; set; }
}

// Evidence hung on one run of a chain.
//
// The file itself lives in the files module like every other upload; this is the link
// saying which approval it belongs to and who put it there. Attaching is not a decision,
// so it carries no status of its own.
public class ApprovalAttachment : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid InstanceId { get; set; }

    public Guid FileId { get; set; }

    // Which round it was attached in. A request returned for a missing fit note and
    // resubmitted with one should show both rounds honestly — the second approver needs
    // to see that the note arrived late, not a tidied history in which it was always
    // there.
    public int Round { get; set; }

    public Guid? UploadedByUserId { get; set; }

    public DateTimeOffset UploadedAt { get; set; }
}

public static class ApprovalEventTypes
{
    public const string Submitted = "submitted";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Returned = "returned";
    public const string Resubmitted = "resubmitted";
    public const string Cancelled = "cancelled";
    public const string Skipped = "skipped";

    // A blocked step found an approver on being asked again. Recorded because a step
    // quietly acquiring somebody to act on it is exactly the kind of change that has to
    // be accountable later.
    public const string Reresolved = "reresolved";

    // The owner decided a request about themselves, because there was nobody else who
    // could. Recorded beside the decision rather than folded into it: an auditor asking
    // "who signed this off" has to be able to find the answer "they did, and here is why
    // that was allowed", instead of discovering it by comparing names.
    public const string DecidedOwn = "decided_own";

    // A step completed without anybody clicking it, because the only person who could act
    // had already approved an earlier step of the same request. The alternative was
    // asking one person the same question twice, which a small company hits whenever the
    // line manager is also the only HR Admin.
    public const string AlreadyDecided = "already_decided";

    // A note without a decision: an approver asking for something, a submitter
    // answering. In the same history as the decisions rather than a store of its own,
    // because "they asked for a receipt, I sent one, they approved it" is one sequence
    // and reading it out of two tables interleaved by timestamp is how it gets told
    // wrongly.
    public const string Commented = "commented";

    // The subject was changed under a chain nobody had decided yet — a leave request's
    // dates corrected before an approver looked at it. Its own type rather than a
    // comment, because a reader who sees a summary that is not what they remember needs
    // to find out why from the timeline, and "commented" does not say it.
    public const string Amended = "amended";
}
