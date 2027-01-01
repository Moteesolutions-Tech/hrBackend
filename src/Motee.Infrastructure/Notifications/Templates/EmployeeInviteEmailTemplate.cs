using Motee.Application.Notifications;
using Motee.Domain.Employees;

namespace Motee.Infrastructure.Notifications.Templates;

// Both invitations are the same act - here is a one-time link, set yourself up - so they
// share a template. What differs is whether the reader is being asked to fill anything
// in, and getting that wrong sends someone looking for a form that is not there.
internal sealed class EmployeeInviteEmailTemplate : IEmailTemplate<EmployeeInviteEmail>
{
    public EmailContent Render(EmployeeInviteEmail model)
    {
        string expires = $"{model.ExpiresAt:d MMMM yyyy}";
        bool credentialsOnly = model.Purpose == InvitationPurpose.Credentials;

        // The company by name wherever it is known. Null rather than a stand-in phrase,
        // because the sentences that name an employer do not all read the same way with
        // one missing - "a company has set up your account" is worse than not saying.
        string? named = string.IsNullOrWhiteSpace(model.CompanyName)
            ? null
            : model.CompanyName.Trim();

        string company = named ?? "a company";

        // Three readers, not two. Somebody already on Motee is choosing nothing and
        // being set up with nothing: they confirm with a code sent to this address. Telling
        // them to pick one would send them to the reset flow for no reason.
        string subject = model.AccountExists
            ? $"You have been invited to join {company} on Motee"
            : credentialsOnly
                ? named is null
                    ? "Set up your Motee password"
                    : $"Set up your Motee password for {named}"
                : $"You have been invited to join {company} on Motee";

        string opening = model.AccountExists
            ? $"You have been invited to join {company} on Motee. "
                + "You will confirm with a code sent to this address — your password "
                + "stays as it is."
            : credentialsOnly
                ? named is null
                    ? "Your Motee account has been set up. Choose a password to sign in."
                    : $"{named} has set up your Motee account. Choose a password to sign in."
                : $"You have been invited to complete your onboarding at {company}.";

        string label = model.AccountExists
            ? "Accept the invitation"
            : credentialsOnly ? "Choose your password" : "Start onboarding";

        return new EmailContent
        {
            Subject = subject,

            TextBody =
                $"{opening}\n\n"
                + $"{model.JoinUrl}\n\n"
                + $"This link works once, and expires on {expires}.",

            HtmlBody =
                EmailLayout.Paragraph(opening)
                + EmailLayout.Button(model.JoinUrl, label)
                + EmailLayout.Note($"This link works once, and expires on {expires}."),
        };
    }
}
