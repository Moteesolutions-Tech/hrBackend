namespace Motee.Api.Contracts;

// The body on a submit route that has nothing else to say.
//
// Three modules hand a record they already hold to the approval engine and take only its
// id: an expense claim, a workforce request and a vacancy. Every other module starts its
// chain from the request that creates the record, and carries the signature on that — so
// these three had nowhere at all to put one, and a chain set to "the submitter must
// sign" refused every submission they made.
//
// Optional in full: the routes still accept no body, so a company that has not turned
// the requirement on sends exactly what it sent before.
public sealed record SignedSubmissionRequest
{
    // A file already uploaded through the files module with purpose ApprovalSignature —
    // referenced rather than posted as bytes, for the same reason the chain's
    // attachments are.
    public Guid? SignatureFileId { get; init; }
}
