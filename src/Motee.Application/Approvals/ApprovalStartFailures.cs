namespace Motee.Application.Approvals;

// What a module should do with a chain that would not start.
//
// Every module that records something and then asks for a decision on it has had to
// answer this, and they answered it differently: leave withdrew the booking, sickness and
// offboarding kept the record, and loans kept the record while reporting success. The
// difference that matters is not which module it is — it is who can fix the problem.
//
// A missing template or a step that resolves to nobody is the company's configuration.
// The person who just submitted cannot change it and should not be stopped by it, so a
// module recording a fact that has already happened lets the record stand and falls back
// to its own approve and reject buttons, which is the flow those screens had before
// chains existed.
//
// A missing declaration or a missing attachment is the opposite. The requirement is one
// the company deliberately configured, the submitter is the only person who can satisfy
// it, and they are still at the keyboard. Letting the record through to the manual flow
// is exactly the bypass the requirement was configured to prevent: "every loan request
// must be signed" becomes "every loan request must be signed unless you leave the
// signature out".
public static class ApprovalStartFailures
{
    public static bool SubmitterCanFix(ApprovalOutcome outcome) =>
        outcome is ApprovalOutcome.SubmitterSignatureRequired
            or ApprovalOutcome.SignatureNotAllowed
            or ApprovalOutcome.AttachmentRequired
            or ApprovalOutcome.AttachmentNotAllowed;

    // Whether the fix is a signature specifically. Clients need this separately from the
    // sentence: a missing declaration means "open the signature pad and submit again",
    // which is neither an error banner nor a retry of the same request, and matching the
    // words of a message to work that out is how a reworded sentence breaks a screen.
    public static bool NeedsSignature(ApprovalOutcome outcome) =>
        outcome is ApprovalOutcome.SubmitterSignatureRequired
            or ApprovalOutcome.SignatureRequired;

    // Whether the company simply has no chain for this document type, which is the one
    // case every module agrees falls through to deciding it by hand.
    public static bool NoChainConfigured(ApprovalOutcome outcome) =>
        outcome == ApprovalOutcome.TemplateNotFound;
}
