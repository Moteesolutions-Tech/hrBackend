using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Onboarding;
using Motee.Application.Organisation;
using Motee.Application.Tenancy;
using Motee.Domain.Common;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Onboarding;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// What a joiner can do holding nothing but the link they were emailed.
//
// Every test here runs with no tenant resolved and nobody signed in, because that is the
// only state a real joiner is ever in. JoinerPackTests covers the same pack through the
// service with a record id already in hand, so it never crosses the token gate — which is
// how the gap these tests close went unnoticed through five thousand green tests: a joiner
// could not file a document at all.
//
// Before accepting they have no session, and the only way to mint a file id was
// POST /api/v1/files, which is [Authorize]. After accepting, AcceptAsync consumes the
// invitation, so JoinerScope.Usable is false and every token-scoped call is refused.
// Either order fails, and the flow only looked like it worked when it was driven from a
// browser already signed in as somebody else — the admin who sent the invitation.
//
// So the order is: fill the pack on the token, declare, then accept last. Accept is what
// submits the pack for review, which only makes sense once it is signed.
[Collection(PostgresCollection.Name)]
public class JoinerLinkTests(PostgresFixture fixture)
{
    private const string TheirEmail = "ada@acme.com";
    private const string TheirPassword = "correct-horse";

    [SkippableFact]
    public async Task ADocumentArrivesWithNothingButTheirLink()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        InviteResult invite = await Invites(owned).InviteAsync(Request(departmentId));

        await ConsentAsync(owned, invite.Token!);

        AsJoiner(owned);

        JoinDocumentResult filed = await Invites(owned).UploadDocumentAsync(
            invite.Token!,
            JoinerDocumentKind.Guarantor1Id,
            Pdf());

        Assert.True(filed.Succeeded, $"{filed.Outcome} / {filed.Pack} / {filed.Rejection}");
        Assert.NotNull(filed.FileId);

        JoinerDocument document = await SingleDocumentAsync();

        Assert.Equal(JoinerDocumentKind.Guarantor1Id, document.Kind);
        Assert.Equal(filed.FileId, document.FileId);

        // Filed against the company that invited them rather than left tenantless: the
        // token is the only thing that says which company this belongs to.
        await using MoteeDbContext read = fixture.CreateContext();

        Assert.Equal(tenantId, read.StoredFiles.IgnoreQueryFilters().Single().TenantId);
    }

    // The privacy notice gates collection. A route around it would be a way to take
    // somebody's identity documents before they agreed to anything.
    [SkippableFact]
    public async Task NothingIsFiledBeforeTheyAcceptThePrivacyNotice()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        InviteResult invite = await Invites(owned).InviteAsync(Request(departmentId));

        AsJoiner(owned);

        JoinDocumentResult filed = await Invites(owned).UploadDocumentAsync(
            invite.Token!,
            JoinerDocumentKind.Guarantor1Id,
            Pdf());

        Assert.False(filed.Succeeded);
        Assert.Equal(JoinerPackOutcome.ConsentMissing, filed.Pack);

        // Refused before it was stored, not stored and then refused. The latter leaves
        // somebody's identity document in the bucket on the strength of a request that
        // was never going to be allowed.
        Assert.Empty(await StoredFilesAsync());
    }

    // A slot one country does not use must not be reachable through this route either.
    [SkippableFact]
    public async Task ASlotThisCountryDoesNotUseIsStillRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) =
            await ArrangeAsync(CountryCode.UnitedKingdom);
        await using ServiceProvider owned = provider;

        InviteResult invite = await Invites(owned).InviteAsync(Request(departmentId));

        await ConsentAsync(owned, invite.Token!);

        AsJoiner(owned);

        JoinDocumentResult filed = await Invites(owned).UploadDocumentAsync(
            invite.Token!,
            JoinerDocumentKind.Guarantor1Id,
            Pdf());

        Assert.False(filed.Succeeded);
        Assert.Equal(JoinerPackOutcome.NotApplicable, filed.Pack);
        Assert.Empty(await StoredFilesAsync());
    }

    // The whole point. A Nigerian joiner files everything asked of them, signs, and only
    // then has an account — the sequence that has never once run end to end.
    [SkippableFact]
    public async Task TheWholePackIsSignedBeforeTheyHaveAnAccount()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        InviteResult invite = await Invites(owned).InviteAsync(Request(departmentId));
        string token = invite.Token!;

        await ConsentAsync(owned, token);

        AsJoiner(owned);

        JoinerDocumentKind[] required =
            [JoinerDocumentKind.Guarantor1Id, JoinerDocumentKind.Guarantor2Id];

        foreach (JoinerDocumentKind kind in required)
        {
            JoinDocumentResult filed =
                await Invites(owned).UploadDocumentAsync(token, kind, Pdf());

            Assert.True(filed.Succeeded, $"{kind}: {filed.Outcome} / {filed.Pack}");
        }

        await AsJoinerAsync(owned, token, async (pack, recordId) =>
        {
            JoinerPackResult guarantors = await pack.SaveGuarantorsAsync(recordId, Guarantors());

            Assert.True(guarantors.Succeeded, guarantors.Outcome.ToString());

            JoinerPackResult declared = await pack.DeclareAsync(recordId, "Ada Okafor");

            Assert.True(
                declared.Succeeded,
                $"{declared.Outcome}: {string.Join(", ", declared.Outstanding)}");

            Assert.Empty(declared.Pack!.Outstanding);
        });

        // Accept comes last, and it is what turns a signed pack into an account.
        AcceptInviteResult accepted = await Invites(owned).AcceptAsync(token, Accept());

        Assert.True(accepted.Succeeded, accepted.Outcome.ToString());

        // Signing in is the only proof that counts. The failure this file exists for was a
        // completed onboarding with nothing to sign in with.
        LoginResult login = await SignInAsync(owned, tenantId);

        Assert.Equal(LoginOutcome.Succeeded, login.Outcome);
        Assert.NotNull(login.AccessToken);

        // And what they filed and signed survives the account being created.
        await using MoteeDbContext read = fixture.CreateContext();

        OnboardingRecord record = read.OnboardingRecords.IgnoreQueryFilters().Single();

        Assert.Equal("Ada Okafor", record.Declaration!.SignedName);
        Assert.Equal(2, read.JoinerDocuments.IgnoreQueryFilters().Count());
    }

    // Once the account exists the link is spent. It must not stay a way to alter somebody's
    // filed documents for the fortnight it would otherwise live.
    [SkippableFact]
    public async Task TheirLinkFilesNothingOnceTheAccountExists()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        InviteResult invite = await Invites(owned).InviteAsync(Request(departmentId));

        await ConsentAsync(owned, invite.Token!);
        await Invites(owned).AcceptAsync(invite.Token!, Accept());

        AsJoiner(owned);

        JoinDocumentResult filed = await Invites(owned).UploadDocumentAsync(
            invite.Token!,
            JoinerDocumentKind.Guarantor1Id,
            Pdf());

        Assert.False(filed.Succeeded);
        Assert.Equal(InvitationOutcome.Consumed, filed.Outcome);
    }

    [SkippableFact]
    public async Task ARevokedLinkFilesNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (Guid tenantId, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        InviteResult invite = await Invites(owned).InviteAsync(Request(departmentId));

        await ConsentAsync(owned, invite.Token!);

        // Withdrawn by the company, which means putting the tenant back first — the
        // consent step above left the provider in the joiner's tenantless state. Asserted
        // rather than assumed: with no tenant the revoke quietly finds no employee and
        // the link stays live, which would pass this test for the wrong reason.
        AsCompany(owned, tenantId);

        IssueInviteResult revoked = await Invites(owned).RevokeAsync(invite.Employee!.Id);

        Assert.True(revoked.Succeeded, revoked.Outcome.ToString());

        AsJoiner(owned);

        JoinDocumentResult filed = await Invites(owned).UploadDocumentAsync(
            invite.Token!,
            JoinerDocumentKind.Guarantor1Id,
            Pdf());

        Assert.False(filed.Succeeded);
        Assert.Equal(InvitationOutcome.Revoked, filed.Outcome);
    }

    // Bytes that contradict the declared type never reach storage, the same as for a photo.
    // A route that skipped the file policy would be the way around it.
    [SkippableFact]
    public async Task AnExecutableRenamedToPdfIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        (_, Guid departmentId, ServiceProvider provider) = await ArrangeAsync();
        await using ServiceProvider owned = provider;

        InviteResult invite = await Invites(owned).InviteAsync(Request(departmentId));

        await ConsentAsync(owned, invite.Token!);

        AsJoiner(owned);

        JoinDocumentResult filed = await Invites(owned).UploadDocumentAsync(
            invite.Token!,
            JoinerDocumentKind.Guarantor1Id,
            new JoinFileUpload
            {
                FileName = "guarantor.pdf",
                ContentType = "application/pdf",
                Content = new MemoryStream("MZ not really a document"u8.ToArray()),
                SizeBytes = 24,
            });

        Assert.False(filed.Succeeded);
        Assert.Equal(FileRejection.ContentDoesNotMatchType, filed.Rejection);
    }

    private async Task<(Guid TenantId, Guid DepartmentId, ServiceProvider Provider)> ArrangeAsync(
        CountryCode? country = null)
    {
        await fixture.ResetAsync();

        Guid tenantId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = tenantId,
                Name = "Acme Corporation",
                Slug = $"acme-{tenantId:N}",
                CountryCode = country ?? CountryCode.Nigeria,
            });

            await seed.SaveChangesAsync();
        }

        ServiceProvider provider = fixture.BuildProvider();
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = tenantId;

        DepartmentResult department = await provider.CreateScope().ServiceProvider
            .GetRequiredService<IDepartmentService>()
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" });

        return (tenantId, department.Department!.Id, provider);
    }

    private async Task<List<StoredFile>> StoredFilesAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext();

        return await read.StoredFiles.IgnoreQueryFilters().AsNoTracking().ToListAsync();
    }

    private async Task<JoinerDocument> SingleDocumentAsync()
    {
        await using MoteeDbContext read = fixture.CreateContext();

        return await read.JoinerDocuments.IgnoreQueryFilters().AsNoTracking().SingleAsync();
    }

    private static IEmployeeInvitationService Invites(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IEmployeeInvitationService>();

    // No explicit tenant and nobody signed in. MutableTenant then falls back to whatever
    // the token makes ambient, exactly as the API's CurrentTenant does for a real joiner.
    private static void AsJoiner(ServiceProvider provider) =>
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = null;

    private static void AsCompany(ServiceProvider provider, Guid tenantId) =>
        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = tenantId;

    // What JoinController.WithScope does: resolve the token to a record, then run as that
    // company for the duration of the call. Used for the pack steps that have no
    // token-level method of their own.
    private static async Task AsJoinerAsync(
        ServiceProvider provider,
        string token,
        Func<IJoinerPackService, Guid, Task> action)
    {
        AsJoiner(provider);

        using IServiceScope scope = provider.CreateScope();

        JoinerScope? resolved = await scope.ServiceProvider
            .GetRequiredService<IEmployeeInvitationService>()
            .ScopeAsync(token);

        Assert.NotNull(resolved);
        Assert.NotNull(resolved.OnboardingRecordId);

        using IDisposable tenant = AmbientTenant.Use(resolved.TenantId);

        await action(
            scope.ServiceProvider.GetRequiredService<IJoinerPackService>(),
            resolved.OnboardingRecordId.Value);
    }

    private static Task ConsentAsync(ServiceProvider provider, string token) =>
        AsJoinerAsync(provider, token, async (pack, recordId) =>
        {
            JoinerPackResult consent = await pack.AcceptPrivacyNoticeAsync(recordId);

            Assert.True(consent.Succeeded, consent.Outcome.ToString());
        });

    private static Task<LoginResult> SignInAsync(ServiceProvider provider, Guid tenantId) =>
        provider.CreateScope().ServiceProvider
            .GetRequiredService<ILoginService>()
            .LoginAsync(new LoginRequest
            {
                Email = TheirEmail,
                Password = TheirPassword,
                TenantId = tenantId,
            });

    private static InviteRequest Request(Guid departmentId) => new()
    {
        FirstName = "Ada",
        LastName = "Okafor",
        Email = TheirEmail,
        JobTitle = "Engineer",
        DepartmentId = departmentId,
        EmploymentType = EmploymentType.FullTime,
        StartDate = new DateOnly(2026, 9, 1),
    };

    private static AcceptInviteRequest Accept() => new()
    {
        Password = TheirPassword,
        Phone = "08012345678",
        Nationality = "Nigerian",
        EmergencyContactName = "Bola Okafor",
        EmergencyContactRelationship = "Sister",
        EmergencyContactPhone = "08087654321",
    };

    private static IReadOnlyList<GuarantorRequest> Guarantors() =>
    [
        new()
        {
            Position = 1,
            Name = "Bola Okafor",
            Relationship = "Sister",
            Occupation = "Teacher",
            Address = "12 Awolowo Road, Lagos",
            Phone = "08087654321",
        },
        new()
        {
            Position = 2,
            Name = "Chidi Eze",
            Relationship = "Former manager",
            Occupation = "Engineer",
            Address = "4 Marina Street, Lagos",
            Phone = "08011122233",
        },
    ];

    private static JoinFileUpload Pdf() => new()
    {
        FileName = "guarantor-id.pdf",
        ContentType = "application/pdf",
        Content = new MemoryStream("%PDF-1.7 a scan of an ID card"u8.ToArray()),
        SizeBytes = 29,
    };
}
