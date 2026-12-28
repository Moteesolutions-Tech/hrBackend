using Motee.Domain.Common;

namespace Motee.Domain.Offboarding;

// What a leaver hands over before they go, and who they hand it to.
//
// Separate from the clearance checklist, which is about returning things. A handover is
// about knowledge: the document nobody else could write, the systems only this person
// has ever logged into, the stakeholder who will ring the week after they leave. The
// clearance list says the laptop came back; this says somebody else can do the job.
//
// Required is the company's call per exit, not a property of the role, and the backend
// takes what it is given. Deciding it here would mean a second opinion on "is this a
// leadership role" to disagree with the one on the screen.
public class OffboardingHandover : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid OffboardingRecordId { get; set; }

    // When true, the exit cannot be completed until every step is done. Default false,
    // so a handover nobody has configured holds nothing up — a gate that switches itself
    // on would strand every exit already in flight.
    public bool Required { get; set; }

    // Who is taking the work on. Optional, and deliberately not part of the gate: a
    // handover often starts before the backfill is hired, and blocking on it would mean
    // the steps could not be worked until somebody was.
    public Guid? SuccessorEmployeeId { get; set; }

    public string? Notes { get; set; }

    // Set when the last step is ticked and cleared when one is unticked, so it always
    // agrees with the steps rather than being a third opinion on whether this is done.
    public DateTimeOffset? CompletedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

// One line of the handover.
//
// A row rather than a jsonb list, matching the clearance item beside it and for the same
// reason: each carries who ticked it and when, and "who signed off that the credentials
// were documented" is a question asked months later, after the person who ticked it has
// themselves left.
public class OffboardingHandoverStep : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid HandoverId { get; set; }

    public required string Label { get; set; }

    public required int Sequence { get; set; }

    public bool Completed { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public Guid? CompletedByUserId { get; set; }
}

public static class Handovers
{
    public const int LongestNotes = 4000;

    public const int LongestLabel = 200;

    // The standard handover every leaver works through, in the order it should be
    // worked. Fixed rather than tenant-editable for the same reason the clearance list
    // is: a configurable checklist nobody has configured is an empty one.
    public static readonly IReadOnlyList<string> Standard =
    [
        "Handover document written",
        "Walkthrough sessions held with successor",
        "Open work and projects reassigned",
        "Key contacts and stakeholders introduced",
        "Files, systems and credentials documented",
    ];

    // Whether the handover stands in the way of signing the exit off.
    //
    // A record with no handover at all does not block. That is not a loophole: nobody
    // has said one is required, and a gate that assumed yes would strand every exit
    // opened before this existed.
    public static bool Blocks(OffboardingHandover? handover, IEnumerable<OffboardingHandoverStep> steps) =>
        handover is { Required: true } && steps.Any(step => !step.Completed);

    // The same rule from counts, for the register. A list of fifty exits reads the
    // counts rather than every step, and the badge beside each row has to agree with the
    // gate the complete button will hit. Kept next to the rule it has to agree with
    // rather than written out again in the service, and HandoverTests holds the two to
    // each other.
    public static bool Blocks(bool required, int stepsCompleted, int stepsTotal) =>
        required && stepsCompleted < stepsTotal;
}
