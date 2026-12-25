using Motee.Domain.Common;

namespace Motee.Domain.Onboarding;

// A joiner's progress through their first months.
//
// Separate from the employee row on purpose. An employee is permanent; onboarding is a
// few months of their life, with its own dates, its own review and its own completion.
// Folding these six columns into Employee would leave them meaningless for the ninety
// percent of staff who are years past this, and would make "who is still onboarding" a
// question about nulls rather than about rows.
public class OnboardingRecord : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    public OnboardingStage Stage { get; set; } = OnboardingStage.PreBoarding;

    // When somebody moved the stage by hand, if anybody has.
    //
    // The daily job works the stage out from the start date, and a record somebody has
    // deliberately put somewhere is not its business: HR moving a late starter back to
    // PreBoarding, and finding it at ThirtyDay again the next morning, is the system
    // arguing with them. One stamp rather than a flag, because "who overrode this and
    // when" is the question asked afterwards.
    public DateTimeOffset? StageSetManuallyAt { get; set; }

    public OnboardingSubmission Submission { get; set; } = OnboardingSubmission.NotStarted;

    // The approval chain reviewing their pack. Null until they submit, and the single
    // source of truth for where the review stands — this record does not keep its own
    // copy of that, because two places to look is how they end up disagreeing.
    public Guid? ApprovalInstanceId { get; set; }

    // Why no chain is attached, when the reason is that none could start.
    //
    // Null covers two opposite situations on its own: a record HR typed in themselves,
    // which needs no review, and a joiner's pack that nobody could be found to review.
    // Both showed as "no review" and were completable, so a company's first hires were
    // signed off with nobody having looked — silently, because the engine's own
    // explanation was produced and then discarded.
    //
    // Holds that explanation: "No line manager is recorded for this employee", not
    // "unstartable". Cleared whenever a chain does start, so it never outlives the
    // problem it describes.
    public string? ReviewUnavailableReason { get; set; }

    // Why this joiner has no tasks, in words.
    //
    // Until lifecycle events started runs, nobody's onboarding had any tasks at all
    // unless somebody remembered to start the run by hand. A company that has archived
    // its onboarding workflow still gets a joiner with an empty checklist, and this is
    // what separates that from a bug.
    //
    // The run itself is not stored here. It is found by subject, so it stays right
    // through a run started late by its own offset, cancelled, or begun by hand before
    // the event fired — none of which would come back to correct a column.
    public string? WorkflowUnavailableReason { get; set; }

    // Accepting the privacy notice, which gates the whole form. Null until they do.
    //
    // Owned here rather than on the employee: consent was given to be onboarded, at a
    // particular version of a particular notice, and tying it to the record keeps it
    // alongside what was collected under it.
    public PrivacyConsent? PrivacyConsent { get; set; }

    // Signing off the completed pack. Null until they submit, and the thing that makes
    // the submission an attestation rather than a form post.
    public JoinerDeclaration? Declaration { get; set; }

    // "Save & finish later": the client's own in-progress form state.
    //
    // Opaque on purpose. This is a partial wizard, mid-edit, and the backend has no
    // business interpreting half-entered fields — validating them would reject drafts for
    // being incomplete, which is what a draft is. It is written on save, handed back on
    // resume, and never read by anything else. The real columns are filled on submit.
    //
    // Stored as jsonb, so what comes back is equivalent rather than byte-identical:
    // Postgres reorders keys and normalises whitespace. That is the right trade — jsonb
    // refuses malformed JSON at the point of writing, where the alternative is storing
    // something that only fails when somebody tries to resume — but it does mean nothing
    // should compare this string to what it sent.
    public string? DraftJson { get; set; }

    // Which step they left off on, so resuming lands there rather than at the start.
    public int? DraftStep { get; set; }

    public DateTimeOffset? DraftSavedAt { get; set; }

    // When their pack last went to HR. Kept across a return-and-resubmit so "waiting
    // since" is answerable, which is the number that tells HR they are the holdup.
    public DateTimeOffset? SubmittedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    // Why this was signed off with gates still open, when it was.
    //
    // Completion is automatic once the pack, the review and the required work are all
    // settled, and most records get there on their own. Some never will: a contractor
    // who needs no induction, a joiner whose reviewer left, a company whose approval
    // route was never configured. Those have to be closable, and the honest version of
    // closing them is saying so rather than quietly marking them complete.
    //
    // Mandatory at the point of closing, which is the whole value of it. "Completed" and
    // "closed because nobody could review it" look identical on a screen and in a report
    // unless the difference is written down, and the audit trail beside this records who
    // decided.
    public string? ClosedEarlyReason { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
