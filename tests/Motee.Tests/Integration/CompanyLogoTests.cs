using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Company;
using Motee.Application.Localization;
using Motee.Domain.Company;
using Motee.Domain.Files;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// The company's logo.
//
// Until this existed the upload worked and the logo never appeared: FilePurpose.CompanyLogo
// was accepted by POST /files, the bytes landed, and Tenant.LogoUrl — read by the login
// screen, /auth/me, the locale bundle, the company profile and the public careers page —
// was written by nothing at all. Five readers, no writer.
//
// Two decisions are worth keeping in view here. The link is minted on read rather than
// stored, for the reason avatars are: the bucket is private, the only URLs that work are
// signed, and S3 caps a signature at seven days, so a URL saved in a column is a broken
// image with a delay on it. And the file has to be a logo — the careers page is read by
// anybody holding the link, so a logo pointed at somebody's contract would hand an
// anonymous caller a signed URL for it.
//
// Written before the service.
[Collection(PostgresCollection.Name)]
public class CompanyLogoTests(PostgresFixture fixture)
{
    private readonly MovableClock _clock = new(
        new DateTimeOffset(2026, 6, 15, 9, 0, 0, TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _ownerUserId;

    [SkippableFact]
    public async Task ACompanyHasNoLogoUntilOneIsSet()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        CompanyProfileDto profile = await Company(provider).ProfileAsync();

        Assert.Null(profile.LogoUrl);
    }

    [SkippableFact]
    public async Task SettingTheLogoPutsALinkToItOnTheProfile()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await LogoFileAsync();

        CompanyResult<CompanyProfileDto> set = await Company(provider).SetLogoAsync(
            new CompanyLogoRequest { FileId = fileId });

        Assert.True(set.Succeeded, $"{set.Outcome} / {set.Refusal}");
        Assert.Contains(fileId.ToString(), set.Value!.LogoUrl);

        CompanyProfileDto reread = await Company(provider).ProfileAsync();

        Assert.Contains(fileId.ToString(), reread.LogoUrl);
    }

    // The point of holding the file id rather than a URL. A signature expires; a column
    // does not, so a stored link is a logo that works for an hour and is broken after.
    [SkippableFact]
    public async Task TheLinkIsMintedOnReadRatherThanStored()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await LogoFileAsync();

        await Company(provider).SetLogoAsync(new CompanyLogoRequest { FileId = fileId });

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Tenant tenant = await read.Tenants
            .IgnoreQueryFilters()
            .FirstAsync(row => row.Id == _tenantId);

        Assert.Equal(fileId, tenant.LogoFileId);

        // And the minted link carries a signature's lifetime, rather than being a bare
        // path the private bucket would refuse.
        CompanyProfileDto profile = await Company(provider).ProfileAsync();

        Assert.Contains("expires=", profile.LogoUrl);
    }

    // The security half. The careers page is read by anybody holding the link, so the
    // logo is the one field on it that an HR admin chooses the bytes of. Pointing it at a
    // contract would publish a signed URL for that contract.
    [SkippableFact]
    public async Task AFileThatIsNotALogoIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid certificate = await FileAsync(
            FilePurpose.CompanyVerificationDocument,
            "certificate-of-incorporation.pdf",
            "application/pdf");

        CompanyResult<CompanyProfileDto> set = await Company(provider).SetLogoAsync(
            new CompanyLogoRequest { FileId = certificate });

        Assert.False(set.Succeeded);
        Assert.Equal(VerificationRefusal.NotALogo, set.Refusal);

        Assert.Null((await Company(provider).ProfileAsync()).LogoUrl);
    }

    [SkippableFact]
    public async Task AFileIdNobodyUploadedIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        CompanyResult<CompanyProfileDto> set = await Company(provider).SetLogoAsync(
            new CompanyLogoRequest { FileId = Guid.NewGuid() });

        Assert.False(set.Succeeded);
        Assert.Equal(VerificationRefusal.LogoFileNotFound, set.Refusal);
    }

    // Another company's logo is another company's file. Indistinguishable from one that
    // does not exist, which is the right answer: saying "that is somebody else's" confirms
    // the id is real.
    [SkippableFact]
    public async Task AnotherCompanysLogoCannotBeBorrowed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        RegisterTenantResult other = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Bello",
            Email = "owner@other.com",
            CompanyName = "Other Limited",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(other.Succeeded, string.Join("; ", other.Errors));

        Guid theirs = await LogoFileAsync(other.TenantId);

        CompanyResult<CompanyProfileDto> set = await Company(provider).SetLogoAsync(
            new CompanyLogoRequest { FileId = theirs });

        Assert.False(set.Succeeded);
        Assert.Equal(VerificationRefusal.LogoFileNotFound, set.Refusal);
    }

    [SkippableFact]
    public async Task ReplacingTheLogoPointsAtTheNewFile()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid first = await LogoFileAsync();
        Guid second = await LogoFileAsync();

        await Company(provider).SetLogoAsync(new CompanyLogoRequest { FileId = first });

        CompanyResult<CompanyProfileDto> replaced = await Company(provider).SetLogoAsync(
            new CompanyLogoRequest { FileId = second });

        Assert.True(replaced.Succeeded, $"{replaced.Outcome} / {replaced.Refusal}");
        Assert.Contains(second.ToString(), replaced.Value!.LogoUrl);
        Assert.DoesNotContain(first.ToString(), replaced.Value.LogoUrl);
    }

    [SkippableFact]
    public async Task RemovingTheLogoLeavesTheProfileWithoutOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Company(provider).SetLogoAsync(
            new CompanyLogoRequest { FileId = await LogoFileAsync() });

        CompanyResult<CompanyProfileDto> removed = await Company(provider).RemoveLogoAsync();

        Assert.True(removed.Succeeded, $"{removed.Outcome} / {removed.Refusal}");
        Assert.Null(removed.Value!.LogoUrl);
        Assert.Null((await Company(provider).ProfileAsync()).LogoUrl);
    }

    // Idempotent on purpose. A second click on Remove is not an error worth a red banner,
    // and the state it asks for is the state it finds.
    [SkippableFact]
    public async Task RemovingALogoThatIsNotThereIsNotAnError()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        CompanyResult<CompanyProfileDto> removed = await Company(provider).RemoveLogoAsync();

        Assert.True(removed.Succeeded, $"{removed.Outcome} / {removed.Refusal}");
        Assert.Null(removed.Value!.LogoUrl);
    }

    // The bundle the frontend themes itself from. It read Tenant.LogoUrl and therefore
    // always read null.
    [SkippableFact]
    public async Task TheLogoReachesTheLocaleBundle()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await LogoFileAsync();

        await Company(provider).SetLogoAsync(new CompanyLogoRequest { FileId = fileId });

        TenantLocaleDto? locale = await Resolve<ITenantLocaleService>(provider)
            .GetCurrentAsync();

        Assert.NotNull(locale);
        Assert.Contains(fileId.ToString(), locale.LogoUrl);
    }

    // The company chooser at sign-in, which is the first place a logo is ever seen and
    // the one place it is shown to somebody not yet inside the company.
    [SkippableFact]
    public async Task TheLogoReachesTheCompanyChooserAtSignIn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await LogoFileAsync();

        await Company(provider).SetLogoAsync(new CompanyLogoRequest { FileId = fileId });

        IReadOnlyList<SignInCompany> companies = await Resolve<ILoginService>(provider)
            .CompaniesAsync(_ownerUserId);

        SignInCompany acme = Assert.Single(companies);

        Assert.Contains(fileId.ToString(), acme.LogoUrl);
    }

    // ── helpers ────────────────────────────────────────────────────────────

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Okafor",
            Email = "owner@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;
        _ownerUserId = registration.UserId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _ownerUserId.ToString();

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static ICompanyService Company(ServiceProvider provider) =>
        Resolve<ICompanyService>(provider);

    private Task<Guid> LogoFileAsync(Guid? tenantId = null) =>
        FileAsync(FilePurpose.CompanyLogo, "logo.png", "image/png", tenantId);

    // Seeded directly rather than uploaded: what is under test is what happens to a file
    // id once it exists, and FileUploadTests already covers the policy that produced it.
    private async Task<Guid> FileAsync(
        FilePurpose purpose,
        string name,
        string contentType,
        Guid? tenantId = null)
    {
        Guid owner = tenantId ?? _tenantId;

        await using MoteeDbContext seed = fixture.CreateContext(owner);

        Guid fileId = Guid.NewGuid();

        seed.StoredFiles.Add(new StoredFile
        {
            Id = fileId,
            TenantId = owner,
            Purpose = purpose,

            // Null, as a tenant-wide file is. The logo belongs to the company, not to
            // anybody in it, and StoredFile.OwnerId says so.
            OwnerId = null,
            FileName = name,
            ContentType = contentType,
            SizeBytes = 4096,
            StorageKey = $"company/{owner}/{fileId}.png",
            UploadedAt = _clock.GetUtcNow(),
        });

        await seed.SaveChangesAsync();

        return fileId;
    }
}
