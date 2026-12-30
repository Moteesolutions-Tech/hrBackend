using Motee.Application.Notifications;

namespace Motee.Infrastructure.Notifications.Templates;

internal sealed class ScheduledReportReadyEmailTemplate
    : IEmailTemplate<ScheduledReportReadyEmail>
{
    public EmailContent Render(ScheduledReportReadyEmail model)
    {
        string rows = $"{model.RowCount:N0}";
        string until = $"{model.AvailableUntil:d MMMM yyyy}";

        // Said plainly, because the recipient did not ask for this and the first question
        // anybody has about an unexpected spreadsheet is why they were sent it.
        const string WhyThis =
            "You are receiving this because somebody scheduled this report to be sent "
            + "to you. Ask whoever set it up to take you off the list if you no longer "
            + "need it.";

        return new EmailContent
        {
            Subject = $"Your scheduled report is ready: {model.ReportName}",

            TextBody =
                $"{model.ReportName} has run and is ready, with {rows} rows.\n\n"
                + $"{model.ReportsUrl}\n\n"
                + "You will need to sign in to download it. The figures are the ones "
                + "you are permitted to see, so your copy may differ from a "
                + "colleague's.\n\n"
                + $"It stays available until {until}.\n\n"
                + WhyThis,

            // No markup around the name. Paragraph escapes what it is given — a report
            // called "Pay <2026" would otherwise arrive with its tags showing, and worse,
            // a name is something a user typed.
            HtmlBody =
                EmailLayout.Paragraph(
                    $"{model.ReportName} has run and is ready, with {rows} rows.")
                + EmailLayout.Button(model.ReportsUrl, "Open the report")
                + EmailLayout.Note(
                    "You will need to sign in to download it. The figures are the ones "
                    + "you are permitted to see, so your copy may differ from a "
                    + "colleague's.")
                + EmailLayout.Note($"It stays available until {until}.")
                + EmailLayout.Note(WhyThis),
        };
    }
}
