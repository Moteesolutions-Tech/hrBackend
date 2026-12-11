using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Notifications;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// Onboarding somebody who is already on Motee.
//
// TenantMembershipTests proves the table allows one address to belong to several
// companies. This file is the flow that has to put a row in it, and until now could not:
// both the issuing and the accepting of an invitation asked `FindByEmailAsync` whether an
// account existed *anywhere* and refused if one did. That question was the right one
// while a user row was a membership. It is the wrong one now — an account existing at
// another company says nothing about whether this one may invite them.
//
// It is also the error the whole migration started from. Employee email is unique per
// tenant so the record saved; account email is unique platform-wide so the invitation
// then refused, which is why onboarding a contractor already on Motee produced a saved
// employee and two conflicts.
//
// The second company never learns their password, never sets it, and never asks for
// it. Accepting is confirmed with a code mailed to the address the invitation reached
// — an administrator typing an address must not be able to attach a stranger's
// account, and nobody should be taught to type one employer's password into another
// employer's form.
[Collection(PostgresCollection.Name)]
public class MultiCompanyOnboardingTests(PostgresFixture fixture)
{
    private const string TheirPassword = "correct-horse";

    private const string TheirEmail = "ada@example.com";

    private sealed record Scene(
        Guid Acme,
        Guid AdaUserId,
        Guid Beta,
        Guid DepartmentId,
        ServiceProvider Provider,
        Mailbox Mail);

    // Captures what was sent, so a test can read the code out of it the way the person
    // joining reads it out of their inbox.
    private sealed class Mailbox : IEmailSender
    {
        private readonly List<EmailMessage> _sent = [];

        public Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
        {
            _sent.Add(message);

            return Task.CompletedTask;
        }

        public string LastCode => Regex.Match(_sent[^1].TextBody, @"\b\d{6}\b").Value;
    }

    // Ada registers Acme, so she has an account and a password of her own. Beta is a
    // separate company that is about to hire her, and the provider is pointed at Beta
    // because Beta is the one doing the onboarding.
    private async Task<Scene> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult acme = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = TheirEmail,
            CompanyName = "Acme Corporation",
            Password = TheirPassword,
            CountryCode = "NG",
        });

        Assert.True(acme.Succeeded, string.Join("; ", acme.Errors));

        RegisterTenantResult beta = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Bola",
            LastName = "Adeyemi",
            Email = "bola@beta.com",
            CompanyName = "Beta Industries",
            Password = TheirPassword,
            CountryCode = "NG",
        });

        Assert.True(beta.Succeeded, string.Join("; ", beta.Errors));

        // Registration leaves the address unverified and login refuses an unconfirmed
        // account, so the sign-in assertions below would fail for a reason that has
        // nothing to do with what this file is about.
        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            ApplicationUser ada = await seed.Users.FirstAsync(row => row.Id == acme.UserId);
            ada.EmailConfirmed = true;
            await seed.SaveChangesAsync();
        }

        Mailbox mail = new();

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<IEmailSender>(mail));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = beta.TenantId;

        DepartmentResult department = await provider.CreateScope().ServiceProvider
            .GetRequiredService<IDepartmentService>()
            .CreateAsync(new DepartmentRequest { Name = "Operations", Code = "OPS" });

        return new Scene(
            acme.TenantId,
            acme.UserId,
            beta.TenantId,
            department.Department!.Id,
            provider,
            mail);
    }

    // What the person joining does: ask for a code, then read it out of their mail.
    private static async Task<string> CodeForAsync(Scene scene, string token)
    {
        JoinCodeResult sent = await Invites(scene.Provider).SendJoinCodeAsync(token);

        Assert.True(sent.Succeeded, $"{sent.Outcome} / account exists: {sent.AccountExists}");
        Assert.True(sent.AccountExists);

        return scene.Mail.LastCode;
    }

    private static IEmployeeInvitationService Invites(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IEmployeeInvitationService>();

    private static async Task<Guid> HireAsync(
        ServiceProvider provider,
        Guid departmentId,
        string email = TheirEmail,
        string firstName = "Ada",
        string lastName = "Okafor")
    {
        EmployeeResult created = await provider.CreateScope().ServiceProvider
            .GetRequiredService<IEmployeeService>()
            .CreateAsync(new EmployeeRequest
            {
                FirstName = firstName,
                LastName = lastName,
                Email = email,
                Phone = "08012345678",
                JobTitle = "Operations Lead",
                DepartmentId = departmentId,
                EmploymentType = EmploymentType.FullTime,
            });

        Assert.True(created.Succeeded, created.Outcome.ToString());

        return created.Employee!.Id;
    }

    private static async Task<LoginResult> SignInAsync(
        ServiceProvider provider,
        Guid tenantId,
        string password) =>
        await provider.CreateScope().ServiceProvider
            .GetRequiredService<ILoginService>()
            .LoginAsync(new LoginRequest
            {
                Email = TheirEmail,
                Password = password,
                TenantId = tenantId,
            });

    private async Task<ApplicationUser> SnapshotAsync(Guid userId)
    {
        await using MoteeDbContext read = fixture.CreateContext();

        return await read.Users.AsNoTracking().FirstAsync(user => user.Id == userId);
    }

    private async Task<List<TenantMembership>> MembershipsAsync(Guid userId)
    {
        await using MoteeDbContext read = fixture.CreateContext();

        return await read.TenantMemberships.AsNoTracking()
            .Where(membership => membership.UserId == userId)
            .ToListAsync();
    }

    // The refusal that started all of this.
    [SkippableFact]
    public async Task SomebodyAlreadyOnMoteeCanBeInvitedByAnotherCompany()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        Scene scene = await ArrangeAsync();
        await using ServiceProvider owned = scene.Provider;

        Guid employeeId = await HireAsync(owned, scene.DepartmentId);

        IssueInviteResult issued = await Invites(owned).IssueAsync(employeeId);

        Assert.True(issued.Succeeded, issued.Outcome.ToString());
        Assert.NotNull(issued.Token);
    }

    // There is no password for them to choose, so the page must not ask them to choose
    // one — nor for the one they already have, which belongs to another company. A flag rather than a third Purpose, because the two questions are
    // independent: Purpose says whether there is a profile to fill in, and somebody
    // invited through Send Invite has one whether or not they hold an account already.
    [SkippableFact]
    public async Task TheirLinkSaysTheyWillConfirmWithACode()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        Scene scene = await ArrangeAsync();
        await using ServiceProvider owned = scene.Provider;

        Guid employeeId = await HireAsync(owned, scene.DepartmentId);
        IssueInviteResult issued = await Invites(owned).IssueAsync(employeeId);

        InvitationPreview preview = (await Invites(owned).PreviewAsync(issued.Token!))!;

        Assert.True(preview.Valid);
        Assert.True(preview.AccountExists);

        // Enough to recognise who is asking, and that it is really their address.
        Assert.Equal(TheirEmail, preview.Email);
        Assert.Equal("Beta Industries", preview.CompanyName);
    }

    // The same link for somebody not yet on Motee has to keep saying "choose one", or
    // every new joiner is asked for a password they have never set.
    [SkippableFact]
    public async Task AnOrdinaryJoinerIsStillAskedToChooseAPassword()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        Scene scene = await ArrangeAsync();
        await using ServiceProvider owned = scene.Provider;

        Guid employeeId = await HireAsync(owned, scene.DepartmentId, "newcomer@beta.com");
        IssueInviteResult issued = await Invites(owned).IssueAsync(employeeId);

        Assert.False((await Invites(owned).PreviewAsync(issued.Token!))!.AccountExists);
    }

    // Accepting creates the membership rather than the account.
    [SkippableFact]
    public async Task AcceptingJoinsTheirExistingAccountToTheSecondCompany()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        Scene scene = await ArrangeAsync();
        await using ServiceProvider owned = scene.Provider;

        Guid employeeId = await HireAsync(owned, scene.DepartmentId);
        IssueInviteResult issued = await Invites(owned).IssueAsync(employeeId);

        AcceptInviteResult accepted = await Invites(owned).AcceptAsync(
            issued.Token!,
            new AcceptInviteRequest { Code = await CodeForAsync(scene, issued.Token!) });

        Assert.True(accepted.Succeeded, accepted.Outcome.ToString());

        await using MoteeDbContext read = fixture.CreateContext();

        // Still one account for the address. Two would be the bug this replaces —
        // two passwords to reset and two places to lock out.
        Assert.Single(await read.Users.AsNoTracking()
            .Where(user => user.NormalizedEmail == TheirEmail.ToUpperInvariant())
            .ToListAsync());

        List<TenantMembership> theirs = await MembershipsAsync(scene.AdaUserId);

        Assert.Equal(2, theirs.Count);

        TenantMembership atBeta = Assert.Single(
            theirs, membership => membership.TenantId == scene.Beta);

        Assert.Equal(employeeId, atBeta.EmployeeId);
        Assert.Equal(MembershipStatus.Active, atBeta.Status);

        // She runs Acme. She works at Beta. Owner is per company, which is the whole
        // reason the flag moved off the account.
        Assert.False(atBeta.IsOwner);
        Assert.True(Assert.Single(theirs, membership => membership.TenantId == scene.Acme).IsOwner);
    }

    // The consent. Without it, typing an address into the employee form would be enough
    // to attach somebody else's account to your company.
    [SkippableFact]
    public async Task TheWrongCodeJoinsNobody()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        Scene scene = await ArrangeAsync();
        await using ServiceProvider owned = scene.Provider;

        Guid employeeId = await HireAsync(owned, scene.DepartmentId);
        IssueInviteResult issued = await Invites(owned).IssueAsync(employeeId);

        // A code was sent, so one exists to get wrong.
        _ = await CodeForAsync(scene, issued.Token!);

        AcceptInviteResult accepted = await Invites(owned)
            .AcceptAsync(issued.Token!, new AcceptInviteRequest { Code = "000000" });

        Assert.Equal(AcceptInviteOutcome.InvalidCode, accepted.Outcome);

        Assert.Single(await MembershipsAsync(scene.AdaUserId));
    }

    // The account is hers; the second company gains a membership and touches nothing
    // else on it.
    //
    // Worth stating as its own test because the credential is not the only thing that
    // could leak across. The name on the account is the one she registered with — Beta
    // calls her what Beta's employee record says, which is per company — and
    // PasswordChangedAt is what her companies' expiry policies measure from, so
    // restamping it here would quietly extend the life of her Acme password.
    //
    // The security stamp covers the credential itself: Identity rolls it whenever the
    // password or security-relevant state changes, so an unchanged stamp is a stronger
    // claim than "the old password still works".
    [SkippableFact]
    public async Task JoiningLeavesTheirAccountExactlyAsItWas()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        Scene scene = await ArrangeAsync();
        await using ServiceProvider owned = scene.Provider;

        ApplicationUser before = await SnapshotAsync(scene.AdaUserId);

        // Beta's record for her, under a different name than she registered with.
        Guid employeeId = await HireAsync(
            owned, scene.DepartmentId, TheirEmail, "Contractor", "Adebayo");

        IssueInviteResult issued = await Invites(owned).IssueAsync(employeeId);

        Assert.True((await Invites(owned)
                .AcceptAsync(
                    issued.Token!,
                    new AcceptInviteRequest { Code = await CodeForAsync(scene, issued.Token!) }))
            .Succeeded);

        ApplicationUser after = await SnapshotAsync(scene.AdaUserId);

        Assert.Equal(before.PasswordHash, after.PasswordHash);
        Assert.Equal(before.SecurityStamp, after.SecurityStamp);
        Assert.Equal(before.PasswordChangedAt, after.PasswordChangedAt);
        Assert.Equal("Ada", after.FirstName);
        Assert.Equal("Okafor", after.LastName);

        // And she is still who she was at the company she runs.
        Assert.Equal(
            LoginOutcome.Succeeded,
            (await SignInAsync(owned, scene.Acme, TheirPassword)).Outcome);
    }

    // Registered but never verified, then invited elsewhere. The link reached her
    // mailbox and she produced the password, which is every proof the verification flow
    // asks for — leaving the account unconfirmed would hand her a membership she cannot
    // use at either company, with no way out but a second email she has already proved
    // she can read.
    [SkippableFact]
    public async Task AcceptingConfirmsAnAddressThatWasNeverVerified()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        Scene scene = await ArrangeAsync();
        await using ServiceProvider owned = scene.Provider;

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            ApplicationUser ada = await seed.Users.FirstAsync(row => row.Id == scene.AdaUserId);
            ada.EmailConfirmed = false;
            await seed.SaveChangesAsync();
        }

        Guid employeeId = await HireAsync(owned, scene.DepartmentId);

        string token = (await Invites(owned).IssueAsync(employeeId)).Token!;

        await Invites(owned).AcceptAsync(
            token,
            new AcceptInviteRequest { Code = await CodeForAsync(scene, token) });

        Assert.True((await SnapshotAsync(scene.AdaUserId)).EmailConfirmed);
    }

    // And the point of joining: she can get in.
    [SkippableFact]
    public async Task TheySignInToTheNewCompanyWithTheSamePassword()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        Scene scene = await ArrangeAsync();
        await using ServiceProvider owned = scene.Provider;

        Guid employeeId = await HireAsync(owned, scene.DepartmentId);
        IssueInviteResult issued = await Invites(owned).IssueAsync(employeeId);

        await Invites(owned).AcceptAsync(
            issued.Token!, new AcceptInviteRequest { Code = await CodeForAsync(scene, issued.Token!) });

        LoginResult atBeta = await SignInAsync(owned, scene.Beta, TheirPassword);

        Assert.Equal(LoginOutcome.Succeeded, atBeta.Outcome);
        Assert.Equal(scene.Beta, atBeta.TenantId);
    }

    // The guard that should remain. Belonging here already is the case where there is
    // genuinely nothing to accept.
    [SkippableFact]
    public async Task SomebodyWhoAlreadyBelongsHereCannotBeInvitedAgain()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        Scene scene = await ArrangeAsync();
        await using ServiceProvider owned = scene.Provider;

        Guid employeeId = await HireAsync(owned, scene.DepartmentId);

        string token = (await Invites(owned).IssueAsync(employeeId)).Token!;

        await Invites(owned).AcceptAsync(
            token,
            new AcceptInviteRequest { Code = await CodeForAsync(scene, token) });

        IssueInviteResult again = await Invites(owned).IssueAsync(employeeId);

        Assert.Equal(IssueInviteOutcome.AccountExists, again.Outcome);
    }

    // Creating the record is not joining them to the company. Manual Entry used to link
    // any unlinked account at the same tenant, which was safe when an account could only
    // ever be at one — it cannot stay, because the address now reaches accounts that
    // belong to somebody else's company and have not agreed to this one.
    [SkippableFact]
    public async Task CreatingTheRecordDoesNotJoinTheirAccountToTheCompany()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        Scene scene = await ArrangeAsync();
        await using ServiceProvider owned = scene.Provider;

        await HireAsync(owned, scene.DepartmentId);

        TenantMembership only = Assert.Single(await MembershipsAsync(scene.AdaUserId));

        Assert.Equal(scene.Acme, only.TenantId);
    }
}
