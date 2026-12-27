namespace Motee.Domain.Approvals;

// What a chain is approving. A string rather than an enum because tenants add their own
// categories at runtime, and a fixed list would need a release to accommodate a company
// that approves something we did not think of.
public static class ApprovalDocumentTypes
{
    public const string Onboarding = "onboarding";
    public const string OffboardingClearance = "offboarding_clearance";
    public const string LeaveRequest = "leave_request";
    public const string WorkforceRequest = "workforce_request";
    // The member keeps the old name because its value does: "job_requisition" is
    // stored on every approval instance and on tenant-saved templates, so renaming
    // the string would orphan chains that are running now. The entity it decides is
    // called Vacancy; this is the one place the two deliberately disagree.
    public const string JobRequisition = "job_requisition";
    public const string Contract = "contract";
    public const string PromotionRequest = "promotion_request";
    public const string TrainingRequest = "training_request";
    public const string AssetRequest = "asset_request";
    public const string ExpenseClaim = "expense_claim";
    public const string LoanRequest = "loan_request";

    // A reported absence somebody has to accept. Unlike the rest of these it is not a
    // request — the person is already off — so the chain confirms a fact rather than
    // granting permission, and a company with no chain configured accepts it outright.
    public const string SicknessAbsence = "sickness_absence";

    // A change to what somebody is paid. Distinct from PromotionRequest, which is an
    // intake form that changes nothing: its "Proposed salary" field is a number on a
    // request, with no salary record for an approval to land on. This one has a row
    // behind it, which is why it is module-driven and that one is not.
    public const string SalaryChange = "salary_change";

    // Moving somebody to another site. Like SalaryChange it has a row behind it, so the
    // decision lands on something rather than on a form field — and unlike it, the
    // decision and the effect are days or months apart: a transfer agreed in November to
    // start in January is approved once and written onto the employee record much later.
    public const string BranchMove = "branch_move";

    public static readonly IReadOnlyList<string> BuiltIn =
    [
        WorkforceRequest, LeaveRequest, JobRequisition, Contract, Onboarding,
        OffboardingClearance, PromotionRequest, TrainingRequest, AssetRequest, ExpenseClaim,
        LoanRequest, SicknessAbsence, SalaryChange, BranchMove,
    ];

    // "asset_request" becomes "Asset request". Derived rather than looked up, so a
    // tenant's own category reads from its own words — a lookup table would not have it,
    // and the fallback would be the raw key on screen.
    public static string Humanise(string key)
    {
        string spaced = key.Replace('_', ' ').Replace('-', ' ').Trim();

        return spaced.Length == 0
            ? key
            : char.ToUpperInvariant(spaced[0]) + spaced[1..].ToLowerInvariant();
    }
}

// Who has to act on a step, expressed as a rule rather than a person — so a template
// outlives the people in it. "The line manager" stays correct when someone changes jobs;
// a named approver does not.
//
// The two positional rules answer "relative to whom" and land on exactly one person.
// Role does not, and that difference runs through the whole engine: a role step is a
// queue anyone holding that access level can act on, and the first to decide decides.
public enum ApproverResolver
{
    LineManager,
    DepartmentHead,

    // Whoever holds a given access level — "someone in HR", "someone in Finance". The
    // level itself is named by ApprovalTemplateStep.RoleId; this enum says only that the
    // step is answered by a role rather than by a position in the org chart.
    //
    // Membership is read when somebody tries to act, never snapshotted at submission.
    // Freezing the members would recreate the exact problem the positional resolvers
    // already guard against: an approval left waiting on somebody who has since left,
    // while their replacement sits looking at an empty queue.
    Role,
}

public enum ApprovalStatus
{
    // Being prepared. Not yet anybody else's problem.
    Draft,

    // With an approver, waiting.
    InProgress,

    Approved,
    Rejected,

    // Sent back for changes. The submitter still owns it.
    Returned,

    Cancelled,
}

public enum ApprovalStepStatus
{
    Pending,
    Approved,
    Rejected,
    Returned,

    // Nobody could be resolved for this step, or a fallback skipped it. Recorded rather
    // than silently passed, because "who approved this" must never answer "nobody, and
    // no trace of why".
    Skipped,
}

public enum ApprovalAction
{
    Submit,
    Approve,
    Reject,
    Return,
    Resubmit,
    Cancel,
}

// The instance-level machine. Steps drive it — approving the last step is what approves
// the whole thing — but the transitions a person can ask for are these.
public static class ApprovalLifecycle
{
    private static readonly Dictionary<(ApprovalStatus From, ApprovalAction Action), ApprovalStatus>
        Transitions = new()
        {
            [(ApprovalStatus.Draft, ApprovalAction.Submit)] = ApprovalStatus.InProgress,
            [(ApprovalStatus.Draft, ApprovalAction.Cancel)] = ApprovalStatus.Cancelled,

            // Decisions come from the step machine below, applied here.
            [(ApprovalStatus.InProgress, ApprovalAction.Approve)] = ApprovalStatus.Approved,
            [(ApprovalStatus.InProgress, ApprovalAction.Reject)] = ApprovalStatus.Rejected,
            [(ApprovalStatus.InProgress, ApprovalAction.Return)] = ApprovalStatus.Returned,
            [(ApprovalStatus.InProgress, ApprovalAction.Cancel)] = ApprovalStatus.Cancelled,

            // Returned is the submitter's again: fix it and send it back round.
            [(ApprovalStatus.Returned, ApprovalAction.Resubmit)] = ApprovalStatus.InProgress,
            [(ApprovalStatus.Returned, ApprovalAction.Cancel)] = ApprovalStatus.Cancelled,

            // Approved, Rejected and Cancelled are absent. A decided approval is the
            // evidence that it was decided; reopening it would let the record disagree
            // with what the people in it actually saw.
        };

    public static bool IsOpen(ApprovalStatus status) =>
        status is ApprovalStatus.Draft or ApprovalStatus.InProgress or ApprovalStatus.Returned;

    public static bool IsFinal(ApprovalStatus status) => AvailableFrom(status).Count == 0;

    public static bool CanApply(ApprovalStatus from, ApprovalAction action) =>
        Transitions.ContainsKey((from, action));

    public static ApprovalStatus? Next(ApprovalStatus from, ApprovalAction action) =>
        Transitions.TryGetValue((from, action), out ApprovalStatus next) ? next : null;

    public static IReadOnlyList<ApprovalAction> AvailableFrom(ApprovalStatus from) =>
        [.. Transitions.Keys.Where(key => key.From == from).Select(key => key.Action).Order()];
}

// What a decision on one step means for the chain as a whole. Kept apart from the
// instance machine because the two answer different questions: this one is "what happens
// to the run", the other is "what may a person ask for".
public static class ApprovalChainRules
{
    // Only the step currently in front of an approver may be decided. Without this, an
    // approver further down the chain could approve early and the order the template
    // describes would mean nothing.
    public static bool CanDecide(ApprovalStepStatus step, ApprovalStatus instance) =>
        step == ApprovalStepStatus.Pending && instance == ApprovalStatus.InProgress;

    // A rejection or a return ends the round immediately: there is no sense asking the
    // next approver about something the last one sent back.
    public static ApprovalStatus? Outcome(
        ApprovalStepStatus decision,
        bool isLastStep) => decision switch
        {
            ApprovalStepStatus.Rejected => ApprovalStatus.Rejected,
            ApprovalStepStatus.Returned => ApprovalStatus.Returned,

            // Approving or skipping the final step approves the whole chain; otherwise
            // the run continues and the instance stays as it is.
            ApprovalStepStatus.Approved or ApprovalStepStatus.Skipped =>
                isLastStep ? ApprovalStatus.Approved : null,

            _ => null,
        };

    // On resubmission every step starts again, including ones already approved.
    //
    // The alternative — resuming from the step that returned it — means the approvals
    // already given were given to a different document. Whoever signed off the original
    // never saw what finally went through, which is exactly the claim an approval chain
    // exists to be able to make.
    public static bool RestartsFromTheBeginning => true;
}
