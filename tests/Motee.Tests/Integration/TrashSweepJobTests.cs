using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Api.Jobs;
using Motee.Application.Exports;
using Motee.Domain.Common;
using Motee.Domain.Documents;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// The two sweeps that were written down and never ran.
//
// Trashing a document set trashed_at and every read filtered on it, so the bin worked
// perfectly and was never emptied: a company's storage only ever grew, and a document
// deleted two years ago was still there to be restored or subpoenaed. And deleting a
// document deliberately left the stored file alone, with a comment saying reaping it
// "belongs to whatever sweeps unreferenced files" — and nothing swept them.
//
// Written before the sweep.
[Collection(PostgresCollection.Name)]
public class TrashSweepJobTests(PostgresFixture fixture)
{
    private static readonly DateTimeOffset Pinned =
        new(2026, 7, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly MovableClock _clock = new(Pinned);

    private readonly FakeStorage _storage = new();

    private Guid _tenantId;
    private Guid _employeeId;
    private Guid _folderId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        _tenantId = Guid.NewGuid();
        _employeeId = Guid.NewGuid();
        _folderId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = _tenantId,
                Name = "Acme",
                Slug = $"acme-{_tenantId:N}",
                CountryCode = CountryCode.Nigeria,
            });

            await seed.SaveChangesAsync();
        }

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Employees.Add(new Employee
            {
                Id = _employeeId,
                TenantId = _tenantId,
                FirstName = "Ada",
                LastName = "Okafor",
                Email = "ada@acme.com",
                JobTitle = "Analyst",
                Status = EmployeeStatus.Active,
                OnboardingMethod = OnboardingMethod.Manual,
                CreatedAt = Pinned,
                UpdatedAt = Pinned,
            });

            seed.DocumentFolders.Add(new DocumentFolder
            {
                Id = _folderId,
                TenantId = _tenantId,
                Name = "Payroll",
                Type = FolderType.Custom,
                CreatedAt = Pinned,
            });

            await seed.SaveChangesAsync();
        }

        ServiceProvider provider = fixture.BuildProvider(services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton<IFileStorage>(_storage);
        });

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        return provider;
    }

    private async Task RunAsync(ServiceProvider provider)
    {
        using IServiceScope scope = provider.CreateScope();

        await new TrashSweepJob(
            scope.ServiceProvider.GetRequiredService<MoteeDbContext>(),
            _storage,
            _clock,
            NullLoggerFor<TrashSweepJob>()).RunAsync();
    }

    private static Microsoft.Extensions.Logging.ILogger<T> NullLoggerFor<T>() =>
        Microsoft.Extensions.Logging.Abstractions.NullLogger<T>.Instance;

    // A stored file and the row that points at it, so the sweep has something to leave
    // alone or take away.
    //
    // No owner by default, which is what a library document looks like: the frontend
    // uploads those with none and the version row holds the id. This used to set one,
    // which quietly made every orphan test here a test of a file that was reachable by
    // its owner — so the rule below had no coverage at all and its absence read as green.
    private async Task<Guid> FileAsync(
        DateTimeOffset uploadedAt,
        string key,
        Guid? ownerId = null,
        FilePurpose purpose = FilePurpose.CompanyDocument)
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.StoredFiles.Add(new StoredFile
        {
            Id = id,
            TenantId = _tenantId,
            Purpose = purpose,
            OwnerId = ownerId,
            FileName = "payslip.pdf",
            ContentType = "application/pdf",
            SizeBytes = 1024,
            StorageKey = key,
            UploadedAt = uploadedAt,
        });

        await seed.SaveChangesAsync();

        _storage.Keys.Add(key);

        return id;
    }

    private async Task<Guid> DocumentAsync(Guid fileId, DateTimeOffset? trashedAt)
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.HrDocuments.Add(new HrDocument
        {
            Id = id,
            TenantId = _tenantId,
            Name = "Payslip",
            Category = DocumentCategory.Report,
            FolderId = _folderId,
            TrashedAt = trashedAt,
            CreatedAt = Pinned.AddYears(-1),
            UpdatedAt = Pinned.AddYears(-1),
        });

        seed.DocumentVersions.Add(new DocumentVersion
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            DocumentId = id,
            StoredFileId = fileId,
            Version = 1,
            SizeBytes = 1024,
            UploadedAt = Pinned.AddYears(-1),
        });

        await seed.SaveChangesAsync();

        return id;
    }

    private async Task<bool> DocumentExistsAsync(Guid id)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.HrDocuments.AnyAsync(document => document.Id == id);
    }

    private async Task<bool> FileExistsAsync(Guid id)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.StoredFiles.AnyAsync(file => file.Id == id);
    }

    // ── emptying the bin ────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ADocumentTrashedOverThirtyDaysAgoIsPurged()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(Pinned.AddYears(-1), "old/payslip.pdf");
        Guid documentId = await DocumentAsync(fileId, Pinned.AddDays(-31));

        await RunAsync(provider);

        Assert.False(await DocumentExistsAsync(documentId));
    }

    // Thirty days means thirty days. Somebody who deletes a contract by mistake has a
    // month to notice, and a sweep that rounded it down would be the thing that lost it.
    [SkippableFact]
    public async Task ADocumentTrashedLastWeekStaysInTheBin()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(Pinned.AddYears(-1), "recent/payslip.pdf");
        Guid documentId = await DocumentAsync(fileId, Pinned.AddDays(-7));

        await RunAsync(provider);

        Assert.True(await DocumentExistsAsync(documentId));
    }

    // The bin is the only thing being emptied. A document in somebody's drawer is deleted
    // by trashing it first, so that one sweep cannot destroy a live record.
    [SkippableFact]
    public async Task ADocumentNobodyTrashedIsLeftAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(Pinned.AddYears(-1), "live/payslip.pdf");
        Guid documentId = await DocumentAsync(fileId, trashedAt: null);

        await RunAsync(provider);

        Assert.True(await DocumentExistsAsync(documentId));
        Assert.True(await FileExistsAsync(fileId));
    }

    // ── reaping what nothing points at ──────────────────────────────────────

    // The half that was named in a comment and never written. An upload that was never
    // attached to anything, or whose record has since been purged, is bytes nobody can
    // reach and nobody is paying attention to.
    [SkippableFact]
    public async Task AFileNothingPointsAtIsReapedWithItsBytes()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid orphan = await FileAsync(Pinned.AddDays(-45), "orphan/cv.pdf");

        await RunAsync(provider);

        Assert.False(await FileExistsAsync(orphan));

        // And the object, not only the row. A sweep that leaves the bytes is a sweep
        // that does not reduce the bill.
        Assert.DoesNotContain("orphan/cv.pdf", _storage.Keys);
    }

    // The rule the whole sweep turns on. A file is shared machinery — the same upload can
    // back a document, an approval attachment and a profile change — so one reference
    // anywhere is enough to keep it.
    [SkippableFact]
    public async Task AFileSomethingStillPointsAtIsKept()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(Pinned.AddYears(-1), "kept/payslip.pdf");
        await DocumentAsync(fileId, trashedAt: null);

        await RunAsync(provider);

        Assert.True(await FileExistsAsync(fileId));
        Assert.Contains("kept/payslip.pdf", _storage.Keys);
    }

    // An upload is referenced a moment after it is stored, not in the same statement, so
    // a sweep with no grace period would race the form still being filled in.
    [SkippableFact]
    public async Task AFileUploadedThisMorningIsLeftAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fresh = await FileAsync(Pinned.AddHours(-2), "fresh/cv.pdf");

        await RunAsync(provider);

        Assert.True(await FileExistsAsync(fresh));
    }

    // Purging the bin is what makes a file unreferenced, which is why the two run in this
    // order — the file is released by the purge and taken on a later pass, once it is old
    // enough in its own right.
    [SkippableFact]
    public async Task PurgingTheBinReleasesTheFileForTheNextSweep()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(Pinned.AddYears(-1), "purged/payslip.pdf");
        Guid documentId = await DocumentAsync(fileId, Pinned.AddDays(-31));

        await RunAsync(provider);

        Assert.False(await DocumentExistsAsync(documentId));

        // Gone in the same pass, because the purge happens before the file sweep and the
        // file is a year old. The ordering is the point: reversed, this would take a
        // second night.
        Assert.False(await FileExistsAsync(fileId));
    }

    // ── references the catalogue cannot see ─────────────────────────────────
    //
    // The sweep asks the database which columns point at a stored file. That question has
    // one blind spot and it is a dangerous one: a file id held inside jsonb is not a
    // column, so a sweep looking only at uuid columns called it unreferenced and deleted
    // somebody's fit note.
    //
    // Five references live in jsonb today. Each gets a test, because "we checked the five"
    // is worth nothing a month from now — these are what fail if the second pass is ever
    // narrowed or dropped.

    [SkippableFact]
    public async Task AReceiptCitedInsideAnExpenseClaimIsKept()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(Pinned.AddDays(-45), "claims/receipt.pdf");

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.ExpenseClaims.Add(new Motee.Domain.Expenses.ExpenseClaim
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                EmployeeId = _employeeId,
                Title = "Taxi to the client",
                Currency = "NGN",
                Merchant = "Bolt",
                Amount = 4_500m,
                ReceiptFileIds = [fileId],
                CreatedAt = Pinned.AddDays(-40),
                UpdatedAt = Pinned.AddDays(-40),
            });

            await seed.SaveChangesAsync();
        }

        await RunAsync(provider);

        Assert.True(await FileExistsAsync(fileId));
        Assert.Contains("claims/receipt.pdf", _storage.Keys);
    }

    // The one with the sharpest edge. A fit note is medical evidence attached to a
    // sickness absence, and losing it is not an inconvenience — it is the document that
    // justified the pay.
    [SkippableFact]
    public async Task AFitNoteOnASicknessRecordIsKept()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(Pinned.AddDays(-45), "sickness/fit-note.pdf");

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.SicknessRecords.Add(new Motee.Domain.Sickness.SicknessRecord
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                EmployeeId = _employeeId,
                StartDate = new DateOnly(2026, 5, 1),
                NotifiedAt = Pinned.AddDays(-60),
                Documents =
                [
                    new Motee.Domain.Sickness.SicknessDocument
                    {
                        Id = Guid.NewGuid(),
                        Kind = Motee.Domain.Sickness.SicknessDocumentKind.FitNote,
                        Name = "fit-note.pdf",
                        FileId = fileId,
                        UploadedAt = Pinned.AddDays(-44),
                    },
                ],
                CreatedAt = Pinned.AddDays(-60),
                UpdatedAt = Pinned.AddDays(-60),
            });

            await seed.SaveChangesAsync();
        }

        await RunAsync(provider);

        Assert.True(await FileExistsAsync(fileId));
    }

    [SkippableFact]
    public async Task AP45ScanOnAStarterRecordIsKept()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(Pinned.AddDays(-45), "starters/p45.pdf");
        Guid onboardingId = await OnboardingAsync();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.StarterTaxRecords.Add(new Motee.Domain.Onboarding.StarterTaxRecord
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                OnboardingRecordId = onboardingId,
                EmployeeId = _employeeId,
                Source = Motee.Domain.Onboarding.StarterTaxSource.P45,
                EmploymentStartDate = new DateOnly(2026, 5, 1),
                RetainUntil = new DateOnly(2032, 5, 1),
                P45 = new Motee.Domain.Onboarding.P45Details
                {
                    DocumentFileId = fileId,
                    LeavingDate = new DateOnly(2026, 4, 30),
                    TaxCodeAtLeaving = "1257L",
                },
                CreatedAt = Pinned.AddDays(-44),
                UpdatedAt = Pinned.AddDays(-44),
            });

            await seed.SaveChangesAsync();
        }

        await RunAsync(provider);

        Assert.True(await FileExistsAsync(fileId));
    }

    // Mine, and the newest of the five. A file answering a question on the application
    // form is stored as the answer's value, because an answer is one shape whatever the
    // question was — so the id sits in jsonb as a string rather than in a column.
    [SkippableFact]
    public async Task AFileAnsweringAnApplicationQuestionIsKept()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(Pinned.AddDays(-45), "applicants/portfolio.pdf");
        Guid vacancyId = await VacancyAsync();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Candidates.Add(new Motee.Domain.Recruitment.Candidate
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                VacancyId = vacancyId,
                FirstName = "Bola",
                LastName = "Adeyemi",
                Email = "bola@example.com",
                Answers =
                [
                    new Motee.Domain.Recruitment.ApplicationAnswer
                    {
                        FieldId = "portfolio",
                        Label = "Portfolio",
                        Type = Motee.Domain.Recruitment.FormFieldType.File,
                        Value = fileId.ToString(),
                        FileName = "portfolio.pdf",
                    },
                ],
                AppliedAt = Pinned.AddDays(-44),
                UpdatedAt = Pinned.AddDays(-44),
            });

            await seed.SaveChangesAsync();
        }

        await RunAsync(provider);

        Assert.True(await FileExistsAsync(fileId));
    }

    // The worst of the five to lose, because the row it belongs to does not exist yet.
    // A pending request to add a qualification carries the certificate in its payload;
    // nothing else points at that file until somebody approves it, and a request can sit
    // for longer than a month.
    [SkippableFact]
    public async Task ACertificateInsideAPendingChangeRequestIsKept()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(Pinned.AddDays(-45), "requests/degree.pdf");

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.EmployeeChangeRequests.Add(new EmployeeChangeRequest
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                EmployeeId = _employeeId,
                Status = ChangeRequestStatus.Pending,
                RecordKind = ProfileRecordKind.Qualification,
                RecordAction = ProfileRecordAction.Add,
                Reason = "Finished my degree.",
                RecordPayload =
                    $$"""{"title":"BSc Computer Science","documentFileId":"{{fileId}}"}""",
                RequestedAt = Pinned.AddDays(-44),
            });

            await seed.SaveChangesAsync();
        }

        await RunAsync(provider);

        Assert.True(await FileExistsAsync(fileId));
    }

    // The second pass spares, it does not resurrect. A file nothing cites — in a column
    // or in jsonb — is still reaped, or the sweep would have stopped doing its job.
    [SkippableFact]
    public async Task AFileNoJsonCitesEitherIsStillReaped()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid kept = await FileAsync(Pinned.AddDays(-45), "claims/kept.pdf");
        Guid orphan = await FileAsync(Pinned.AddDays(-45), "claims/orphan.pdf");

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.ExpenseClaims.Add(new Motee.Domain.Expenses.ExpenseClaim
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                EmployeeId = _employeeId,
                Title = "Hotel",
                Currency = "NGN",
                Merchant = "Radisson",
                Amount = 90_000m,
                ReceiptFileIds = [kept],
                CreatedAt = Pinned.AddDays(-40),
                UpdatedAt = Pinned.AddDays(-40),
            });

            await seed.SaveChangesAsync();
        }

        await RunAsync(provider);

        Assert.True(await FileExistsAsync(kept));
        Assert.False(await FileExistsAsync(orphan));
    }

    // ── files that are the record, not a reference to one ───────────────────
    //
    // The Documents tab on a profile and guarantors' identity documents are uploaded
    // against an employee and listed straight back by purpose and owner. Nothing holds
    // the id, so "nothing points at this" was true of all of them and the sweep would
    // have taken every one thirty days after upload.

    [SkippableFact]
    public async Task ADocumentFiledAgainstAnEmployeeIsKept()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(
            Pinned.AddDays(-45),
            "profile/passport.pdf",
            ownerId: _employeeId,
            purpose: FilePurpose.EmployeeDocument);

        await RunAsync(provider);

        Assert.True(await FileExistsAsync(fileId));
        Assert.Contains("profile/passport.pdf", _storage.Keys);
    }

    // A photo nothing points at goes, owner or no owner.
    //
    // This test used to assert the opposite, and was right when it was written: nothing
    // wrote Employee.AvatarFileId except the invitation path, so a photo held by its
    // owner alone was the only record of it. Now that HR and the change-request path
    // both write that column, an avatar with an owner and nobody citing it is a replaced
    // one, a rejected one, or a request somebody abandoned — and sparing those on the
    // owner kept every photo anybody ever uploaded, for good.
    //
    // The owner on an avatar is provenance, the same as the vacancy on a careers upload:
    // it says who the picture is of, not that anything is using it.
    [SkippableFact]
    public async Task AProfilePhotoNothingPointsAtIsReaped()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(
            Pinned.AddDays(-45),
            "profile/photo.png",
            ownerId: _employeeId,
            purpose: FilePurpose.EmployeeAvatar);

        await RunAsync(provider);

        Assert.False(await FileExistsAsync(fileId));
    }

    // The photo actually on the record stays, which the column pass already covers:
    // employees.avatar_file_id is a uuid column named for a file.
    [SkippableFact]
    public async Task ThePhotoOnTheRecordIsKept()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(
            Pinned.AddDays(-45),
            "profile/photo.png",
            ownerId: _employeeId,
            purpose: FilePurpose.EmployeeAvatar);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Employees.Single(employee => employee.Id == _employeeId).AvatarFileId = fileId;

            await seed.SaveChangesAsync();
        }

        await RunAsync(provider);

        Assert.True(await FileExistsAsync(fileId));
    }

    // The one the column pass cannot see. An employee's photo request holds the file id
    // in requested_value, which is text — not a uuid column named for a file, and not
    // jsonb — so neither of the two passes finds it. Reaping it would leave a pending
    // request pointing at nothing, which on approval writes an id that resolves to no
    // picture: a person with no photo and no explanation.
    [SkippableFact]
    public async Task APhotoWaitingOnAPendingRequestIsKept()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(
            Pinned.AddDays(-45),
            "profile/photo.png",
            ownerId: _employeeId,
            purpose: FilePurpose.EmployeeAvatar);

        await RequestAsync(fileId, ChangeRequestStatus.Pending);

        await RunAsync(provider);

        Assert.True(await FileExistsAsync(fileId));
    }

    // Decided, so there is nothing left waiting on it. An approved request has already
    // written the id onto the record, where the column pass holds it; a rejected or
    // withdrawn one is a photo nobody chose.
    [SkippableTheory]
    [InlineData(ChangeRequestStatus.Rejected)]
    [InlineData(ChangeRequestStatus.Withdrawn)]
    public async Task APhotoFromARequestThatWasDecidedAgainstIsReaped(ChangeRequestStatus status)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(
            Pinned.AddDays(-45),
            "profile/photo.png",
            ownerId: _employeeId,
            purpose: FilePurpose.EmployeeAvatar);

        await RequestAsync(fileId, status);

        await RunAsync(provider);

        Assert.False(await FileExistsAsync(fileId));
    }

    // A pending request about anything else does not accidentally spare files: the value
    // is not uuid-shaped, so nothing matches it.
    [SkippableFact]
    public async Task APendingRequestThatIsNotAboutAFileSparesNothing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(
            Pinned.AddDays(-45),
            "profile/photo.png",
            ownerId: _employeeId,
            purpose: FilePurpose.EmployeeAvatar);

        await RequestAsync("0803 123 4567", ChangeRequestStatus.Pending, "phone");

        await RunAsync(provider);

        Assert.False(await FileExistsAsync(fileId));
    }

    // Named because the frontend asked for it by name.
    //
    // hr/contracts/hooks.ts uploads the signed letter as an employeeDocument against the
    // employee, then calls POST /contracts/{id}/file-to-documents, which turns it into a
    // document with a version holding the id. Two things could have reaped it: the owner
    // rule, had employeeDocument been swept on an owner the way an avatar now is, and
    // the document release, had filing it left the version without the id.
    [SkippableFact]
    public async Task AContractLetterFiledIntoDocumentsIsKept()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(
            Pinned.AddDays(-45),
            "contracts/letter.pdf",
            ownerId: _employeeId,
            purpose: FilePurpose.EmployeeDocument);

        await RunAsync(provider);

        Assert.True(await FileExistsAsync(fileId));
        Assert.Contains("contracts/letter.pdf", _storage.Keys);
    }

    private Task RequestAsync(Guid fileId, ChangeRequestStatus status) =>
        RequestAsync(fileId.ToString(), status, ProfileFields.PhotoKey);

    private async Task RequestAsync(string value, ChangeRequestStatus status, string field)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.EmployeeChangeRequests.Add(new EmployeeChangeRequest
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = _employeeId,
            Field = field,
            RequestedValue = value,
            Reason = "New picture.",
            Status = status,
            RequestedAt = Pinned.AddDays(-40),
        });

        await seed.SaveChangesAsync();
    }

    // The exception, and the reason the rule is not "an owner is enough". A careers
    // upload records the vacancy it came from so an application can be checked against
    // it — provenance, not reachability. It is also the only upload an anonymous caller
    // can reach, so keeping it on an owner alone would let anybody park files for ever.
    [SkippableFact]
    public async Task AnAbandonedCareersUploadIsStillReaped()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid vacancyId = await VacancyAsync();

        Guid fileId = await FileAsync(
            Pinned.AddDays(-45),
            "applicants/never-sent.pdf",
            ownerId: vacancyId,
            purpose: FilePurpose.CandidateDocument);

        await RunAsync(provider);

        Assert.False(await FileExistsAsync(fileId));
        Assert.DoesNotContain("applicants/never-sent.pdf", _storage.Keys);
    }

    // The company logo. Uploaded with no owner — it belongs to the company rather than to
    // anybody in it — so the only thing standing between it and the reaper is
    // tenants.logo_file_id, found by the catalogue pass like any other *_file_id column.
    //
    // Here rather than only in the convention test because the convention holding in
    // principle and the sweep sparing the file are two different claims, and this is the
    // one a company notices.
    [SkippableFact]
    public async Task TheCompanyLogoIsKept()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(
            Pinned.AddDays(-45),
            "company/logo.png",
            purpose: FilePurpose.CompanyLogo);

        await LogoAsync(fileId);

        await RunAsync(provider);

        Assert.True(await FileExistsAsync(fileId));
        Assert.Contains("company/logo.png", _storage.Keys);
    }

    // And the other half: replacing a logo is what makes the old one an orphan. Nothing
    // deletes it at the time — the sweep is the one place that decides — so a logo
    // changed by mistake is recoverable until the grace period runs out, and then goes.
    [SkippableFact]
    public async Task ALogoThatHasBeenReplacedIsReaped()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid replaced = await FileAsync(
            Pinned.AddDays(-45),
            "company/old-logo.png",
            purpose: FilePurpose.CompanyLogo);

        Guid current = await FileAsync(
            Pinned.AddDays(-45),
            "company/new-logo.png",
            purpose: FilePurpose.CompanyLogo);

        await LogoAsync(replaced);
        await LogoAsync(current);

        await RunAsync(provider);

        Assert.False(await FileExistsAsync(replaced));
        Assert.True(await FileExistsAsync(current));
    }

    // HR's library uploads with no owner, so purging a document releases its file through
    // the version row alone. A test rather than a claim, because the case below is the
    // same scenario with one field different.
    [SkippableFact]
    public async Task ALibraryDocumentsFileStillGoesWhenTheBinIsEmptied()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(Pinned.AddYears(-1), "library/handbook.pdf");
        Guid documentId = await DocumentAsync(fileId, Pinned.AddDays(-31));

        await RunAsync(provider);

        Assert.False(await DocumentExistsAsync(documentId));
        Assert.False(await FileExistsAsync(fileId));
    }

    // One file, reachable two ways, which is what My Documents creates: it uploads with
    // the employee's own id as the owner and then files it as a document. The version row
    // going was not enough — the owner kept the file reachable, so it was spared for ever
    // and stayed on the employee's Documents tab after the bin said it was permanently
    // deleted. Both references have to be given up together.
    [SkippableFact]
    public async Task APurgedMyDocumentsFileGoesEvenThoughItHadAnOwner()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid fileId = await FileAsync(
            Pinned.AddYears(-1),
            "mine/contract.pdf",
            ownerId: _employeeId,
            purpose: FilePurpose.EmployeeDocument);

        Guid documentId = await DocumentAsync(fileId, Pinned.AddDays(-31));

        await RunAsync(provider);

        Assert.False(await DocumentExistsAsync(documentId));
        Assert.False(await FileExistsAsync(fileId));
        Assert.DoesNotContain("mine/contract.pdf", _storage.Keys);
    }

    // The other half of the same rule: giving up the owner must not reach a file that is
    // only on the Documents tab and was never filed as a document at all.
    [SkippableFact]
    public async Task PurgingOneDocumentLeavesAnotherEmployeesFilingAlone()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        Guid purged = await FileAsync(
            Pinned.AddYears(-1),
            "mine/old.pdf",
            ownerId: _employeeId,
            purpose: FilePurpose.EmployeeDocument);

        Guid documentId = await DocumentAsync(purged, Pinned.AddDays(-31));

        Guid filedOnly = await FileAsync(
            Pinned.AddYears(-1),
            "profile/passport-2.pdf",
            ownerId: _employeeId,
            purpose: FilePurpose.EmployeeDocument);

        await RunAsync(provider);

        Assert.False(await DocumentExistsAsync(documentId));
        Assert.False(await FileExistsAsync(purged));
        Assert.True(await FileExistsAsync(filedOnly));
    }

    private async Task<Guid> OnboardingAsync()
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.OnboardingRecords.Add(new Motee.Domain.Onboarding.OnboardingRecord
        {
            Id = id,
            TenantId = _tenantId,
            EmployeeId = _employeeId,
            CreatedAt = Pinned.AddDays(-60),
            UpdatedAt = Pinned.AddDays(-60),
        });

        await seed.SaveChangesAsync();

        return id;
    }

    private async Task<Guid> VacancyAsync()
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Vacancies.Add(new Motee.Domain.Recruitment.Vacancy
        {
            Id = id,
            TenantId = _tenantId,
            PositionTitle = "Staff Engineer",
            Status = Motee.Domain.Recruitment.VacancyStatus.Open,
            Openings = 1,
            CreatedAt = Pinned.AddDays(-60),
            UpdatedAt = Pinned.AddDays(-60),
        });

        await seed.SaveChangesAsync();

        return id;
    }

    // Points the tenant at a logo. Called twice to replace one, which is the whole of what
    // "replacing a logo" does — the old file is left for this sweep to find.
    private async Task LogoAsync(Guid fileId)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        Motee.Domain.Tenants.Tenant tenant = await seed.Tenants
            .IgnoreQueryFilters()
            .FirstAsync(row => row.Id == _tenantId);

        tenant.LogoFileId = fileId;

        await seed.SaveChangesAsync();
    }

    // Storage that records what it holds, so a test can say whether the bytes went.
    private sealed class FakeStorage : IFileStorage
    {
        public HashSet<string> Keys { get; } = [];

        public Task SaveAsync(
            string key,
            Stream content,
            string contentType,
            CancellationToken cancellationToken = default)
        {
            Keys.Add(key);

            return Task.CompletedTask;
        }

        public Task<Stream?> OpenReadAsync(
            string key, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(Keys.Contains(key) ? new MemoryStream() : null);

        public Task<string> GetDownloadUrlAsync(
            string key,
            TimeSpan validFor,
            string? downloadFileName = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult($"https://files.test/{key}");

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            Keys.Remove(key);

            return Task.CompletedTask;
        }
    }
}
