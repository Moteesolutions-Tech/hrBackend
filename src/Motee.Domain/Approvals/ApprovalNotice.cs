namespace Motee.Domain.Approvals;

// What the bell says when something is waiting on somebody to decide it.
//
// Here rather than in the notifier because the subject type is part of the API the
// client reads — it is what says the notification's SubjectId is an approval and not a
// leave booking — and because the wording is worth being able to assert against without
// standing up a database.
public static class ApprovalNotice
{
    // Not ApprovalIntake.SubjectType, which is a different thing wearing a similar
    // name: that one is the engine's own subject for a request with no module behind it,
    // and it appears on approval instances. This appears on notifications, where
    // SubjectId is always the approval however the chain was started.
    public const string Subject = "approval";

    // "Leave request needs your approval".
    //
    // The request type leads, because a bell with four rows in it is only useful if each
    // row says what it is before the person opens it. Not the chain's own title, which
    // is about the thing rather than about what is being asked — "Annual leave, 3–10
    // July" does not say anybody has to do something.
    public static string TitleFor(string documentType) =>
        $"{ApprovalDocumentTypes.Humanise(documentType)} needs your approval";

    // The detail under it: what the request is, and who it came from. Both are
    // optional — a module that supplies neither leaves the step's own label, which at
    // least says which hat the person is being asked to wear.
    public static string BodyFor(string? title, string? submittedBy, string? stepLabel)
    {
        string[] parts =
        [
            .. string.IsNullOrWhiteSpace(title) ? Array.Empty<string>() : [title.Trim()],
            .. string.IsNullOrWhiteSpace(submittedBy)
                ? Array.Empty<string>()
                : [$"from {submittedBy.Trim()}"],
            .. string.IsNullOrWhiteSpace(stepLabel) ? Array.Empty<string>() : [stepLabel.Trim()],
        ];

        return parts.Length == 0 ? "Waiting on your decision." : string.Join(" · ", parts);
    }
}
