using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Files;
using Motee.Application.Sickness;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Sickness;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Permanently clearing the written medical detail from absences past the company's
// retention period.
//
// What is kept matters as much as what goes. An absence is also a pay record and a
// monitoring record: delete the row and sick pay stops reconciling, a Bradford score
// changes retroactively, and a disability-related exclusion stops excluding anything. So
// the row stays, the writing goes, and these tests pin the line between them.
[Collection(PostgresCollection.Name)]
public class SicknessRetentionTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 30);

    private static readonly byte[] Pdf = [0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x34];

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _adaId;

    [SkippableFact]
    public async Task AnAbsencePastTheRetentionPeriodHasItsWritingCleared()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        // Seven years ago, against the seeded retention of seventy-two months.
        Guid recordId = await AbsenceAsync(provider, new DateOnly(2019, 3, 4), documents: 2);

        SicknessPurgeTally taken = await Settings(provider).PurgeRetainedDetailAsync();

        Assert.Equal(1, taken.Records);
        Assert.Equal(2, taken.Documents);
        Assert.Equal(72, taken.RetentionMonths);
        Assert.Equal(new DateOnly(2019, 3, 8), taken.Oldest);

        SicknessRecord after = await RecordAsync(recordId);

        Assert.Null(after.ReasonDetail);
        Assert.Null(after.RtwNotes);
        Assert.Null(after.ExclusionReason);
        Assert.Empty(after.Documents);
    }

    // The row and everything a published figure was derived from survive. Deleting the
    // absence itself would stop sick pay reconciling and would change a Bradford score
    // the company has already quoted to somebody.
    [SkippableFact]
    public async Task ThePersonTheDatesAndTheKindAllSurvive()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid recordId = await AbsenceAsync(provider, new DateOnly(2019, 3, 4));

        await Settings(provider).PurgeRetainedDetailAsync();

        SicknessRecord after = await RecordAsync(recordId);

        Assert.Equal(_adaId, after.EmployeeId);
        Assert.Equal(new DateOnly(2019, 3, 4), after.StartDate);
        Assert.Equal(new DateOnly(2019, 3, 8), after.EndDate);
        Assert.Equal(SicknessReason.MentalHealth, after.Reason);
        Assert.Equal(SicknessKind.Sickness, after.Kind);
        Assert.Equal(SicknessApprovalStatus.Approved, after.ApprovalStatus);

        // The category stays, because it is why this absence sits outside the score.
        // Only the written case for it goes.
        Assert.Equal(ProtectedCategory.Disability, after.ExclusionCategory);
    }

    // The attachments are the point: a fit note names a diagnosis on its face, so
    // clearing the reference without deleting the file would leave the sensitive part
    // behind under an id that is still in the audit trail.
    [SkippableFact]
    public async Task TheAttachedFilesAreDeletedFromStorageToo()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsenceAsync(provider, new DateOnly(2019, 3, 4), documents: 2);

        await using (MoteeDbContext check = fixture.CreateContext(_tenantId))
        {
            Assert.Equal(2, await check.StoredFiles.CountAsync());
        }

        await Settings(provider).PurgeRetainedDetailAsync();

        await using MoteeDbContext after = fixture.CreateContext(_tenantId);

        Assert.Equal(0, await after.StoredFiles.CountAsync());
    }

    [SkippableFact]
    public async Task AnAbsenceInsideTheRetentionPeriodIsLeftAlone()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        // Last year. The period has not run.
        Guid recordId = await AbsenceAsync(provider, new DateOnly(2025, 3, 4), documents: 1);

        SicknessPurgeTally taken = await Settings(provider).PurgeRetainedDetailAsync();

        Assert.Equal(0, taken.Records);
        Assert.Equal(0, taken.Documents);

        SicknessRecord after = await RecordAsync(recordId);

        Assert.Equal("Felt awful, could not stand up.", after.ReasonDetail);
        Assert.Single(after.Documents);
    }

    // An absence with no end date is one somebody has not come back from, however old the
    // start date is.
    [SkippableFact]
    public async Task AnAbsenceStillRunningIsNeverCleared()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid recordId = await AbsenceAsync(
            provider, new DateOnly(2019, 3, 4), ongoing: true);

        Assert.Equal(0, (await Settings(provider).PurgeRetainedDetailAsync()).Records);
        Assert.NotNull((await RecordAsync(recordId)).ReasonDetail);
    }

    // The preview is what HR confirm against, so it has to count exactly what the purge
    // would take — and take nothing itself.
    [SkippableFact]
    public async Task ThePreviewCountsTheSameSetAndChangesNothing()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        Guid old = await AbsenceAsync(provider, new DateOnly(2019, 3, 4), documents: 2);
        await AbsenceAsync(provider, new DateOnly(2018, 1, 8), documents: 1);
        await AbsenceAsync(provider, new DateOnly(2025, 3, 4), documents: 3);

        SicknessPurgeTally preview = await Settings(provider).RetentionPreviewAsync();

        Assert.Equal(2, preview.Records);
        Assert.Equal(3, preview.Documents);
        Assert.Equal(new DateOnly(2018, 1, 12), preview.Oldest);
        Assert.Equal(new DateOnly(2019, 3, 8), preview.Newest);

        // Nothing taken.
        Assert.NotNull((await RecordAsync(old)).ReasonDetail);

        SicknessPurgeTally taken = await Settings(provider).PurgeRetainedDetailAsync();

        Assert.Equal(preview.Records, taken.Records);
        Assert.Equal(preview.Documents, taken.Documents);
    }

    // Pressing it twice is not a second deletion of nothing: a record already cleared has
    // nothing left to take, so the second run reports zero rather than counting the same
    // rows again.
    [SkippableFact]
    public async Task ASecondRunFindsNothingLeftToTake()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsenceAsync(provider, new DateOnly(2019, 3, 4), documents: 1);

        Assert.Equal(1, (await Settings(provider).PurgeRetainedDetailAsync()).Records);
        Assert.Equal(0, (await Settings(provider).PurgeRetainedDetailAsync()).Records);
        Assert.Equal(0, (await Settings(provider).RetentionPreviewAsync()).Records);
    }

    // The company's own answer, honoured. A company that keeps records for two years
    // reaches absences a company that keeps them for six does not.
    [SkippableFact]
    public async Task AShorterRetentionPeriodReachesNewerRecords()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsenceAsync(provider, new DateOnly(2023, 3, 4), documents: 1);

        // Six years by default, so a three-year-old absence is untouched.
        Assert.Equal(0, (await Settings(provider).RetentionPreviewAsync()).Records);

        await RetentionAsync(provider, months: 24);

        Assert.Equal(1, (await Settings(provider).RetentionPreviewAsync()).Records);
        Assert.Equal(1, (await Settings(provider).PurgeRetainedDetailAsync()).Records);
    }

    // Somebody else's company is somebody else's retention period, and their records are
    // not in this company's sweep.
    [SkippableFact]
    public async Task AnotherCompanysAbsencesAreNotTouched()
    {
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsenceAsync(provider, new DateOnly(2019, 3, 4), documents: 1);

        Guid otherTenant = Guid.NewGuid();
        Guid otherEmployee = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Domain.Tenants.Tenant
            {
                Id = otherTenant,
                Name = "Other",
                Slug = $"other-{otherTenant:N}",
                CountryCode = Domain.Common.CountryCode.Nigeria,
            });

            await seed.SaveChangesAsync();
        }

        await using (MoteeDbContext seed = fixture.CreateContext(otherTenant))
        {
            seed.Employees.Add(new Employee
            {
                Id = otherEmployee,
                TenantId = otherTenant,
                FirstName = "Bisi",
                LastName = "Eze",
                Email = $"bisi-{otherEmployee:N}@other.com",
                JobTitle = "Analyst",
                Status = EmployeeStatus.Active,
                OnboardingMethod = OnboardingMethod.Manual,
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow(),
            });

            seed.SicknessRecords.Add(new SicknessRecord
            {
                Id = Guid.NewGuid(),
                TenantId = otherTenant,
                EmployeeId = otherEmployee,
                Kind = SicknessKind.Sickness,
                StartDate = new DateOnly(2019, 3, 4),
                EndDate = new DateOnly(2019, 3, 8),
                AbsenceState = AbsenceState.Returned,
                Reason = SicknessReason.MentalHealth,
                ReasonDetail = "Not this company's business.",
                NotifiedAt = _clock.GetUtcNow(),
                ReportedAt = _clock.GetUtcNow(),
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow(),
            });

            await seed.SaveChangesAsync();
        }

        Assert.Equal(1, (await Settings(provider).PurgeRetainedDetailAsync()).Records);

        await using MoteeDbContext theirs = fixture.CreateContext(otherTenant);

        SicknessRecord untouched = await theirs.SicknessRecords.FirstAsync();

        Assert.Equal("Not this company's business.", untouched.ReasonDetail);
    }

    // ── seeding ──────────────────────────────────────────────────────────────

    private async Task<ServiceProvider> ArrangeAsync()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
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
        _adaId = Guid.NewGuid();

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;
        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            registration.UserId.ToString();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Employees.Add(new Employee
            {
                Id = _adaId,
                TenantId = _tenantId,
                FirstName = "Ada",
                LastName = "Okafor",
                Email = "ada@acme.com",
                JobTitle = "Analyst",
                Status = EmployeeStatus.Active,
                StartDate = new DateOnly(2018, 1, 2),
                OnboardingMethod = OnboardingMethod.Manual,
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow(),
            });

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static ISicknessSettingsService Settings(ServiceProvider provider) =>
        Resolve<ISicknessSettingsService>(provider);

    private static async Task RetentionAsync(ServiceProvider provider, int months)
    {
        SicknessSettingsDto current = await Settings(provider).SettingsAsync();

        SicknessSettingsResult saved = await Settings(provider).SaveSettingsAsync(
            current with { RetentionMonths = months });

        Assert.True(saved.Succeeded, saved.Refusal.ToString());
    }

    private async Task<SicknessRecord> RecordAsync(Guid id)
    {
        await using MoteeDbContext context = fixture.CreateContext(_tenantId);

        return await context.SicknessRecords.AsNoTracking()
            .FirstAsync(record => record.Id == id);
    }

    // One absence with every written field filled in, so a purge has something to take
    // from each of them.
    private async Task<Guid> AbsenceAsync(
        ServiceProvider provider,
        DateOnly startDate,
        int documents = 0,
        bool ongoing = false)
    {
        List<SicknessDocument> attached = [];

        for (int index = 0; index < documents; index++)
        {
            FileUploadResult uploaded = await Resolve<IFileUploadService>(provider)
                .UploadAsync(new FileUpload
                {
                    Purpose = FilePurpose.EmployeeDocument,
                    OwnerId = _adaId,
                    FileName = $"fit-note-{index}.pdf",
                    ContentType = "application/pdf",
                    Content = new MemoryStream(Pdf),
                    SizeBytes = Pdf.Length,
                });

            Assert.True(uploaded.Succeeded, uploaded.Rejection.ToString());

            attached.Add(new SicknessDocument
            {
                Id = Guid.NewGuid(),
                Kind = SicknessDocumentKind.FitNote,
                Name = $"fit-note-{index}.pdf",
                FileId = uploaded.File!.Id,
                UploadedAt = _clock.GetUtcNow(),
            });
        }

        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.SicknessRecords.Add(new SicknessRecord
        {
            Id = id,
            TenantId = _tenantId,
            EmployeeId = _adaId,
            Kind = SicknessKind.Sickness,
            StartDate = startDate,
            EndDate = ongoing ? null : startDate.AddDays(4),
            AbsenceState = ongoing ? AbsenceState.Ongoing : AbsenceState.Returned,
            Reason = SicknessReason.MentalHealth,
            ReasonDetail = "Felt awful, could not stand up.",
            ApprovalStatus = SicknessApprovalStatus.Approved,
            ExclusionCategory = ProtectedCategory.Disability,
            ExclusionReason = "Related to a long-term condition.",
            RtwStatus = ongoing ? RtwStatus.NotDue : RtwStatus.Completed,
            RtwNotes = "Discussed a phased return and reduced hours.",
            Documents = attached,
            NotifiedAt = _clock.GetUtcNow(),
            ReportedAt = _clock.GetUtcNow(),
            CreatedAt = _clock.GetUtcNow(),
            UpdatedAt = _clock.GetUtcNow(),
        });

        await seed.SaveChangesAsync();

        return id;
    }
}
