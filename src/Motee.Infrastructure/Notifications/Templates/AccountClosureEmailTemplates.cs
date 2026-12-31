using System.Globalization;
using Motee.Application.Notifications;

namespace Motee.Infrastructure.Notifications.Templates;

// The confirmation gate. Reads as a question, not a receipt: following the link is what
// starts the account closing, so the mail has to make clear that doing nothing is safe
// and say plainly what to do if the owner did not ask for this.
internal sealed class AccountClosureRequestedEmailTemplate
    : IEmailTemplate<AccountClosureRequestedEmail>
{
    public EmailContent Render(AccountClosureRequestedEmail model)
    {
        string by = string.IsNullOrWhiteSpace(model.RequestedByName)
            ? "Somebody"
            : model.RequestedByName;

        string deadline = model.ConfirmBy.ToString(
            "d MMMM yyyy 'at' HH:mm 'UTC'", CultureInfo.InvariantCulture);

        return new EmailContent
        {
            Subject = $"Confirm closing the {model.CompanyName} account",

            TextBody =
                $"{by} asked to close the Motee account for {model.CompanyName}.\n\n"
                + "Nothing has been deleted, and nothing will be unless you confirm it "
                + "here:\n\n"
                + $"{model.ConfirmUrl}\n\n"
                + $"This link stops working on {deadline}. If you do nothing, the "
                + "request lapses and the account carries on as normal.\n\n"
                + $"If you confirm, the account closes immediately and everybody except "
                + $"you is signed out. The data is then kept for {model.GraceDays} days "
                + "before it is deleted, and you can stop it at any point in that "
                + "window from Settings.\n\n"
                + "If you did not ask for this, do not follow the link — and change your "
                + "password, because somebody with access to the account asked to close "
                + "it.",

            HtmlBody =
                EmailLayout.Paragraph(
                    $"{by} asked to close the Motee account for "
                    + $"<strong>{model.CompanyName}</strong>.")
                + EmailLayout.Paragraph(
                    "Nothing has been deleted, and nothing will be unless you confirm it.")
                + EmailLayout.Button(model.ConfirmUrl, "Confirm closing the account")
                + EmailLayout.Note(
                    $"This link stops working on {deadline}. If you do nothing, the "
                    + "request lapses and the account carries on as normal.")
                + EmailLayout.Note(
                    "If you confirm, the account closes immediately and everybody except "
                    + $"you is signed out. The data is then kept for {model.GraceDays} "
                    + "days before it is deleted, and you can stop it at any point in "
                    + "that window from Settings.")
                + EmailLayout.Note(
                    "If you did not ask for this, do not follow the link — and change "
                    + "your password, because somebody with access to the account asked "
                    + "to close it."),
        };
    }
}

// Confirmed, and counting down. The window to change their mind is the one thing this
// process gives them, so it is the thing the mail is about.
internal sealed class AccountClosureScheduledEmailTemplate
    : IEmailTemplate<AccountClosureScheduledEmail>
{
    public EmailContent Render(AccountClosureScheduledEmail model)
    {
        string on = model.PurgeOn.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);

        return new EmailContent
        {
            Subject = $"The {model.CompanyName} account closes on {on}",

            TextBody =
                $"The Motee account for {model.CompanyName} is now closed to everybody "
                + "except you.\n\n"
                + $"Its data will be deleted on {on}. Until then you can stop this and "
                + "restore access for everybody:\n\n"
                + $"{model.SettingsUrl}\n\n"
                + "After that date the deletion cannot be undone. If you need an export "
                + "of anything, take it before then.",

            HtmlBody =
                EmailLayout.Paragraph(
                    $"The Motee account for <strong>{model.CompanyName}</strong> is now "
                    + "closed to everybody except you.")
                + EmailLayout.Paragraph($"Its data will be deleted on <strong>{on}</strong>.")
                + EmailLayout.Button(model.SettingsUrl, "Stop the closure")
                + EmailLayout.Note(
                    "After that date the deletion cannot be undone. If you need an "
                    + "export of anything, take it before then."),
        };
    }
}
