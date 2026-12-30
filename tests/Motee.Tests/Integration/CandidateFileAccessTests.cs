using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Files;
using Motee.Domain.Authorization;
using Motee.Domain.Files;
using Motee.Domain.Recruitment;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// Whether the hiring team can open the files the hiring process produces.
//
// Reported as B21. Every file read resolved through EmployeeBehindAsync, which asks five
// tables — the owner column, joiner documents, change requests, certifications, photos —
// and a candidate is behind none of them, because a candidate is not an employee. So a
// CV came back 404 to everybody except whoever uploaded it, and an applicant uploads
// their own from the careers link with no account at all. Nobody could open it.
//
// It covers the CV, the cover letter, a file answering a form question, the signature a
// candidate draws on their offer, the countersigned letter, and an offer letter a
// colleague attaches.
//
// The rule is the record's rule, deliberately: a candidate's file is readable by whoever
// may read the candidate. GET /candidates and GET /candidates/{id} carry
// [RequiresPermission("talent.recruitment", View)] with no scope floor — a candidate has
// no department to narrow by — so the file matches that and nothing looser. That module
// is not in SelfServicePolicy, so holding it is always a deliberate access level rather
// than something every signed-in employee has.
//
// Written before the fix.
[Collection(PostgresCollection.Name)]
public class CandidateFileAccessTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _hrUserId;
    private Guid _vacancyId;
    private Guid _candidateId;

    private const string Recruitment = "talent.recruitment";
    private const string Employees = "organization.employees";

    // ── what an applicant uploads ───────────────────────────────────────────

    // The fault as reported. The CV arrives through the public form: no account, no
    // session, so no uploader to fall back on.
    [SkippableFact]
    public async Task TheHiringTeamCanOpenACandidatesCv()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid cv = await ApplicantUploadAsync(provider);
        Guid recruiter = await AccountAsync(provider, "recruiter", Recruitment);

        As(provider, recruiter);

        Assert.NotNull(await Files(provider).OpenAsync(cv, Viewer.Nobody));
    }

    // Same purpose, same rule: a file answering a form question is stored by the same
    // anonymous route, and its id lives inside the answer rather than in a column.
    [SkippableFact]
    public async Task TheHiringTeamCanOpenAFileAnsweringAFormQuestion()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid answer = await ApplicantUploadAsync(provider, "portfolio.pdf");
        Guid recruiter = await AccountAsync(provider, "recruiter", Recruitment);

        As(provider, recruiter);

        Assert.NotNull(await Files(provider).OpenAsync(answer, Viewer.Nobody));
    }

    [SkippableFact]
    public async Task TheHiringTeamCanReadACandidateFilesDetails()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid cv = await ApplicantUploadAsync(provider);
        Guid recruiter = await AccountAsync(provider, "recruiter", Recruitment);

        As(provider, recruiter);

        StoredFileDto? found = await Files(provider).GetAsync(cv, Viewer.Nobody);

        Assert.Equal("cv.pdf", found?.FileName);
    }

    // ── signing an offer ────────────────────────────────────────────────────

    // The drawn signature, stored under its own purpose by the token-only link. Same
    // door, same absence of an account.
    [SkippableFact]
    public async Task TheHiringTeamCanOpenACandidatesDrawnSignature()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid signature = await ApplicantUploadAsync(
            provider, "signature.png", FilePurpose.OfferSignature);

        Guid recruiter = await AccountAsync(provider, "recruiter", Recruitment);

        As(provider, recruiter);

        Assert.NotNull(await Files(provider).OpenAsync(signature, Viewer.Nobody));
    }

    // An offer letter a colleague attaches, which carries an ordinary document purpose.
    // Only the reference from the offer says it belongs to hiring, so the purpose rule
    // cannot answer for this one.
    [SkippableFact]
    public async Task TheHiringTeamCanOpenAnOfferLetterAColleagueAttached()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid colleague = Guid.NewGuid();
        As(provider, colleague);

        Guid letter = await UploadAsync(provider, "offer.pdf", FilePurpose.EmployeeDocument);

        await AttachToAnOfferAsync(provider, letter);

        Guid recruiter = await AccountAsync(provider, "recruiter", Recruitment);
        As(provider, recruiter);

        Assert.NotNull(await Files(provider).OpenAsync(letter, Viewer.Nobody));
    }

    // The countersigned copy, generated rather than uploaded, referenced by its own
    // column on the signature row.
    [SkippableFact]
    public async Task TheHiringTeamCanOpenTheCountersignedLetter()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        As(provider, Guid.NewGuid());

        Guid signed = await UploadAsync(provider, "signed.pdf", FilePurpose.EmployeeDocument);

        await SignedLetterAsync(provider, signed);

        Guid recruiter = await AccountAsync(provider, "recruiter", Recruitment);
        As(provider, recruiter);

        Assert.NotNull(await Files(provider).OpenAsync(signed, Viewer.Nobody));
    }

    // ── who is refused ──────────────────────────────────────────────────────

    // The reason this is gated on the module rather than allowed outright. A CV is
    // somebody's personal data, and the fact that they do not work here is not a reason
    // to show it to everybody who does.
    [SkippableFact]
    public async Task AnAccountHoldingNothingCannotOpenACandidatesCv()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid cv = await ApplicantUploadAsync(provider);
        Guid nobody = await AccountAsync(provider, "nobody", module: null);

        As(provider, nobody);

        Assert.Null(await Files(provider).OpenAsync(cv, Viewer.Nobody));
    }

    // Holding the employees module is not holding recruitment. This is the test that
    // would catch a fix written as "anybody with any access level".
    [SkippableFact]
    public async Task AnotherModuleIsNotRecruitment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid cv = await ApplicantUploadAsync(provider);
        Guid staffer = await AccountAsync(provider, "staffer", Employees);

        As(provider, staffer);

        Assert.Null(await Files(provider).OpenAsync(cv, Viewer.Nobody));
    }

    // Self scope is not a narrowing here — a candidate has no department and no manager,
    // so there is nothing for a scope to cut. Whoever may read the record may read its
    // files, which is what the controller already allows, and a rule that pretended
    // otherwise would be a second rule disagreeing with the first.
    [SkippableFact]
    public async Task TheNarrowestRecruitmentGrantStillOpensIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid cv = await ApplicantUploadAsync(provider);

        Guid recruiter = await AccountAsync(
            provider, "recruiter", Recruitment, new DataScope { Kind = DataScopeKind.Self });

        As(provider, recruiter);

        Assert.NotNull(await Files(provider).OpenAsync(cv, Viewer.Nobody));
    }

    // Deleting is not reading. The uploader may take their own file back and somebody
    // who reaches everybody may remove one; holding the recruitment module does neither,
    // or a recruiter could destroy the evidence of what was signed.
    [SkippableFact]
    public async Task RecruitmentDoesNotGrantDeleting()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid cv = await ApplicantUploadAsync(provider);
        Guid recruiter = await AccountAsync(provider, "recruiter", Recruitment);

        As(provider, recruiter);

        Assert.False(await Files(provider).DeleteAsync(cv, Viewer.Nobody));
    }

    // ── the list ────────────────────────────────────────────────────────────

    // The list narrows by the same rule as the read, which is the property FileAccessTests
    // exists to hold: where the two disagree, the looser one decides what leaks.
    [SkippableFact]
    public async Task TheHiringTeamListsCandidateDocuments()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await ApplicantUploadAsync(provider);
        await ApplicantUploadAsync(provider, "portfolio.pdf");

        Guid recruiter = await AccountAsync(provider, "recruiter", Recruitment);
        As(provider, recruiter);

        Assert.Equal(
            2,
            (await Files(provider).ListAsync(
                FilePurpose.CandidateDocument, null, Viewer.Nobody)).Count);
    }

    [SkippableFact]
    public async Task AnAccountHoldingNothingListsNoCandidateDocuments()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await ApplicantUploadAsync(provider);

        Guid nobody = await AccountAsync(provider, "nobody", module: null);
        As(provider, nobody);

        Assert.Empty(await Files(provider).ListAsync(
            FilePurpose.CandidateDocument, null, Viewer.Nobody));
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;
        _hrUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider();

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        As(provider, _hrUserId);

        await SeedVacancyAndCandidateAsync();

        return provider;
    }

    // Seeded directly. The point here is the file rule, and going through the vacancy
    // service would drag publishing, approvals and the application form into a test
    // about who may open a PDF.
    private async Task SeedVacancyAndCandidateAsync()
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        _vacancyId = Guid.NewGuid();
        _candidateId = Guid.NewGuid();

        seed.Vacancies.Add(new Vacancy
        {
            Id = _vacancyId,
            TenantId = _tenantId,
            PositionTitle = "Backend Engineer",
            Status = VacancyStatus.Open,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.Candidates.Add(new Candidate
        {
            Id = _candidateId,
            TenantId = _tenantId,
            VacancyId = _vacancyId,
            FirstName = "Tunde",
            LastName = "Bello",
            Email = "tunde@example.com",
            AppliedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    // An account with one module at company scope, or with no access level at all when
    // the module is null. Seeded rather than created through the service, because what
    // this reads is IUserPermissions, and that reads these two tables.
    private async Task<Guid> AccountAsync(
        ServiceProvider provider,
        string handle,
        string? module,
        DataScope? scope = null)
    {
        _ = provider;

        Guid userId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Users.Add(new ApplicationUser
        {
            Id = userId,
            FirstName = handle,
            LastName = "Adeyemi",
            Email = $"{handle}@acme.com",
            NormalizedEmail = $"{handle.ToUpperInvariant()}@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            Status = MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        if (module is not null)
        {
            Guid levelId = Guid.NewGuid();

            seed.AccessLevels.Add(new AccessLevel
            {
                Id = levelId,
                TenantId = _tenantId,
                Name = $"{handle} level",
                Kind = AccessLevelKind.Custom,
                Status = AccessLevelStatus.Active,
                Scope = scope ?? new DataScope { Kind = DataScopeKind.All },
                Permissions =
                [
                    new ModulePermission
                    {
                        Module = module,
                        Access = true,
                        Actions = [PermissionAction.View],
                    },
                ],
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            seed.UserAccessLevels.Add(new UserAccessLevel
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                UserId = userId,
                AccessLevelId = levelId,
                AssignedAt = DateTimeOffset.UtcNow,
            });
        }

        await seed.SaveChangesAsync();

        return userId;
    }

    private async Task AttachToAnOfferAsync(ServiceProvider provider, Guid fileId)
    {
        _ = provider;

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.CandidateOffers.Add(new CandidateOffer
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            CandidateId = _candidateId,
            AttachmentFileId = fileId,
            SentAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    private async Task SignedLetterAsync(ServiceProvider provider, Guid fileId)
    {
        _ = provider;

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Guid offerId = Guid.NewGuid();

        seed.CandidateOffers.Add(new CandidateOffer
        {
            Id = offerId,
            TenantId = _tenantId,
            CandidateId = _candidateId,
            SentAt = DateTimeOffset.UtcNow,
        });

        seed.OfferSignatures.Add(new OfferSignature
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            CandidateOfferId = offerId,
            TokenHash = "not-a-real-token",
            SignedFileId = fileId,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    private static IFileUploadService Files(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<IFileUploadService>();

    private static void As(ServiceProvider provider, Guid? userId) =>
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            userId?.ToString();

    private static readonly byte[] Pdf = [0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x34];

    private static readonly byte[] Png =
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02];

    // What the public form does: no signed-in user, so no uploader on the row, and the
    // vacancy as the owner so an application can only name files uploaded against it.
    private async Task<Guid> ApplicantUploadAsync(
        ServiceProvider provider,
        string fileName = "cv.pdf",
        FilePurpose purpose = FilePurpose.CandidateDocument)
    {
        As(provider, null);

        Guid id = await UploadAsync(provider, fileName, purpose, _vacancyId);

        await using MoteeDbContext check = fixture.CreateContext(_tenantId);

        Assert.Null(await check.StoredFiles
            .Where(file => file.Id == id)
            .Select(file => file.UploadedByUserId)
            .FirstAsync());

        return id;
    }

    private static async Task<Guid> UploadAsync(
        ServiceProvider provider,
        string fileName,
        FilePurpose purpose,
        Guid? ownerId = null)
    {
        bool image = fileName.EndsWith(".png", StringComparison.Ordinal);

        FileUploadResult result = await Files(provider).UploadAsync(new FileUpload
        {
            Purpose = purpose,
            OwnerId = ownerId,
            FileName = fileName,
            ContentType = image ? "image/png" : "application/pdf",
            Content = new MemoryStream(image ? Png : Pdf),
            SizeBytes = image ? Png.Length : Pdf.Length,
        });

        Assert.True(result.Succeeded, result.Rejection.ToString());

        return result.File!.Id;
    }
}
