using Motee.Domain.Auth;
using Motee.Domain.Employees;

namespace Motee.Application.Notifications;

// Every kind of email the system sends, in one place. A model carries the facts; the
// template beside it decides the words. Reading this file tells you what Motee is
// capable of sending, which was previously only discoverable by grepping for string
// concatenation inside services.

// The verification code itself. Purpose selects the wording - the same code is used to
// confirm an address and to authorise a password reset, and telling someone the wrong
// one is how phishing training gets undone.
public sealed record OtpCodeEmail
{
    public required string Code { get; init; }

    public required TimeSpan Lifetime { get; init; }

    public required OtpPurpose Purpose { get; init; }
}

// Sent when someone tries to register with an address that already has an account.
//
// This exists because the registration endpoint must answer identically whether or not
// the address is known - otherwise anyone can test a list of addresses and learn which
// belong to Motee customers. The response says "check your email" either way, and the
// mailbox is where the two cases diverge, because only the real owner can read it.
//
// It is also a security notice in its own right: if the recipient did not attempt this,
// somebody else is typing their address into sign-up forms.
public sealed record AccountAlreadyExistsEmail
{
    public required string SignInUrl { get; init; }

    public required string ForgotPasswordUrl { get; init; }
}

// A finished CSV export. The link is pre-signed and bypasses the app, so the wording has
// to say plainly that anyone holding it can read the file.
public sealed record ExportReadyEmail
{
    public required int RowCount { get; init; }

    public required string DownloadUrl { get; init; }

    public required TimeSpan LinkLifetime { get; init; }

    public required DateTimeOffset AvailableUntil { get; init; }
}

// A scheduled report that has been produced and is waiting.
//
// Deliberately not ExportReadyEmail, and the difference is the link. That one carries a
// signed link straight to storage, which is right for a file somebody asked for in the
// last few minutes and will click immediately — and wrong for one that arrives unasked on
// the first of the month, because a signed link works for anybody the mail reaches.
//
// This one points into the app. The recipient signs in and the download is minted for
// their own session, so a scheduled salary report forwarded out of the company is a link
// to a sign-in page rather than a spreadsheet.
public sealed record ScheduledReportReadyEmail
{
    public required string ReportName { get; init; }

    public required int RowCount { get; init; }

    // Into the product, not into the bucket. Opening it requires a session.
    public required string ReportsUrl { get; init; }

    public required DateTimeOffset AvailableUntil { get; init; }
}

// The way into the product for someone who has a record but no account. Purpose is the
// difference between "finish your onboarding" and "your employer already did it, just
// pick a password" - the second must not imply there is a form to fill in.
public sealed record EmployeeInviteEmail
{
    public required string JoinUrl { get; init; }

    // Whose invitation this is. Without it the mail said "you have been invited to join
    // a company on Motee", which reads as a mailing list rather than as their employer
    // writing to them - and somebody invited by two companies could not tell which one
    // a link belonged to.
    //
    // Nullable only because the employee's tenant is read for it and a missing row
    // should not stop the invitation going out; the wording falls back to what it was.
    public string? CompanyName { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public required InvitationPurpose Purpose { get; init; }

    // They are on Motee already, at another company. Nothing is being set up for them,
    // so the mail must not say a password is waiting to be chosen - they sign in with
    // the one they have, and that is also how they agree to join.
    public bool AccountExists { get; init; }
}

// Somebody has asked to close the company account.
//
// Sent to the owner's own address, and nothing happens until the link in it is
// followed. That is the whole point of this mail: it is the gate a hijacked session
// cannot get through, so it has to read as a question rather than a receipt — and it
// has to say plainly what happens if the owner did not ask for this.
public sealed record AccountClosureRequestedEmail
{
    public required string CompanyName { get; init; }

    public required string ConfirmUrl { get; init; }

    public required DateTimeOffset ConfirmBy { get; init; }

    // Who asked. Named, because the owner reading this needs to know whether it was
    // them an hour ago or somebody else entirely.
    public string? RequestedByName { get; init; }

    public required int GraceDays { get; init; }
}

// Confirmed, and now counting down. A separate mail rather than silence, because the
// window to change their mind is the one thing this process gives them and nobody
// benefits from it going unmentioned.
public sealed record AccountClosureScheduledEmail
{
    public required string CompanyName { get; init; }

    public required DateOnly PurgeOn { get; init; }

    public required string SettingsUrl { get; init; }
}
