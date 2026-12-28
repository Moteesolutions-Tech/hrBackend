using Microsoft.EntityFrameworkCore;
using Motee.Application.Employees;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Contracts;
using Motee.Domain.Employees;
using Motee.Domain.Leave;
using Motee.Domain.Onboarding;
using Motee.Domain.Performance;
using Motee.Domain.Sickness;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Authorization;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Employees;

// Qualifications, background checks, preferences, guarantors and the timeline.
//
// Every method starts the same way and that is the point: the employee has to be inside
// the viewer's reach before anything is read or written. SelfServicePolicy grants every
// signed-in employee View on organization.employees at Self scope, so the permission
// attribute admits all of them and narrowing is the endpoint's job — a lesson this
// codebase learned four times over.
internal sealed class EmployeeProfileRecordService(
    MoteeDbContext dbContext,
    EmployeeReach reach,
    ICurrentTenant currentTenant,
    TimeProvider timeProvider) : IEmployeeProfileRecordService
{
    // How far ahead something counts as expiring soon. A quarter: long enough to renew
    // a DBS check or a visa, short enough that the list stays a list of things to do.
    private const int ExpirySoonDays = 90;

    // ── qualifications ──────────────────────────────────────────────────────

    public async Task<IReadOnlyList<QualificationDto>?> QualificationsAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return null;
        }

        DateOnly today = await TodayAsync(cancellationToken);

        List<EmployeeQualification> rows = await dbContext.EmployeeQualifications
            .AsNoTracking()
            .Where(row => row.EmployeeId == employeeId)

            // Newest award first, with anything undated at the top: a course in progress
            // is the thing somebody is most likely to be looking for.
            .OrderByDescending(row => row.AwardedOn == null)
            .ThenByDescending(row => row.AwardedOn)
            .ToListAsync(cancellationToken);

        return [.. rows.Select(row => Describe(row, today))];
    }

    public async Task<ProfileRecordResult<QualificationDto>> SaveQualificationAsync(
        Viewer viewer,
        Guid employeeId,
        Guid? id,
        QualificationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return ProfileRecordResult<QualificationDto>.Failed(ProfileRecordOutcome.NotFound);
        }

        if (string.IsNullOrWhiteSpace(request.Title))
        {
            return ProfileRecordResult<QualificationDto>.Failed(
                ProfileRecordOutcome.TitleRequired);
        }

        // An expiry before the award describes nothing real, and the database refuses it
        // too — checked here so the caller gets a named reason rather than a constraint
        // violation.
        if (Backwards(request.AwardedOn, request.ExpiresOn))
        {
            return ProfileRecordResult<QualificationDto>.Failed(
                ProfileRecordOutcome.DatesOutOfOrder);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        EmployeeQualification row;

        if (id is Guid existing)
        {
            EmployeeQualification? found = await dbContext.EmployeeQualifications
                .FirstOrDefaultAsync(candidate => candidate.Id == existing, cancellationToken);

            if (found is null)
            {
                return ProfileRecordResult<QualificationDto>.Failed(
                    ProfileRecordOutcome.NotFound);
            }

            // Refused rather than moved: an id arriving under the wrong employee is a
            // bug in the caller, and quietly reassigning somebody's degree is worse than
            // failing.
            if (found.EmployeeId != employeeId)
            {
                return ProfileRecordResult<QualificationDto>.Failed(
                    ProfileRecordOutcome.WrongEmployee);
            }

            row = found;
        }
        else
        {
            row = new EmployeeQualification
            {
                Id = Guid.NewGuid(),
                EmployeeId = employeeId,
                Title = request.Title.Trim(),
                CreatedAt = now,
            };

            dbContext.EmployeeQualifications.Add(row);
        }

        row.Kind = request.Kind;
        row.Title = request.Title.Trim();
        row.Institution = Trimmed(request.Institution);
        row.FieldOfStudy = Trimmed(request.FieldOfStudy);
        row.Grade = Trimmed(request.Grade);
        row.AwardedOn = request.AwardedOn;
        row.ExpiresOn = request.ExpiresOn;
        row.Verification = request.Verification;
        row.DocumentFileId = request.DocumentFileId;
        row.Notes = Trimmed(request.Notes);
        row.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return ProfileRecordResult<QualificationDto>.Ok(
            Describe(row, await TodayAsync(cancellationToken)));
    }

    public async Task<ProfileRecordOutcome> RemoveQualificationAsync(
        Viewer viewer,
        Guid employeeId,
        Guid id,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return ProfileRecordOutcome.NotFound;
        }

        EmployeeQualification? row = await dbContext.EmployeeQualifications
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (row is null)
        {
            return ProfileRecordOutcome.NotFound;
        }

        if (row.EmployeeId != employeeId)
        {
            return ProfileRecordOutcome.WrongEmployee;
        }

        dbContext.EmployeeQualifications.Remove(row);

        await dbContext.SaveChangesAsync(cancellationToken);

        return ProfileRecordOutcome.Succeeded;
    }

    // ── background checks ───────────────────────────────────────────────────

    // ── languages ───────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<LanguageDto>?> LanguagesAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return null;
        }

        List<EmployeeLanguage> rows = await dbContext.EmployeeLanguages
            .AsNoTracking()
            .Where(row => row.EmployeeId == employeeId)
            .ToListAsync(cancellationToken);

        return
        [
            // Strongest first, then alphabetically: somebody scanning for who can
            // take a call in a language wants the native speakers at the top.
            //
            // Ordered here rather than in SQL because the proficiency is stored as
            // its name, so the database would sort it alphabetically — Basic first,
            // Native fourth — which is close enough to a real order to look right
            // and be wrong. A person's languages are a handful of rows.
            .. rows
                .OrderBy(row => row.Proficiency)
                .ThenBy(row => row.Language, StringComparer.OrdinalIgnoreCase)
                .Select(Describe),
        ];
    }

    public async Task<ProfileRecordResult<LanguageDto>> SaveLanguageAsync(
        Viewer viewer,
        Guid employeeId,
        Guid? id,
        LanguageRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return ProfileRecordResult<LanguageDto>.Failed(ProfileRecordOutcome.NotFound);
        }

        if (string.IsNullOrWhiteSpace(request.Language))
        {
            return ProfileRecordResult<LanguageDto>.Failed(ProfileRecordOutcome.TitleRequired);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        EmployeeLanguage row;

        if (id is Guid existing)
        {
            EmployeeLanguage? found = await dbContext.EmployeeLanguages
                .FirstOrDefaultAsync(candidate => candidate.Id == existing, cancellationToken);

            if (found is null)
            {
                return ProfileRecordResult<LanguageDto>.Failed(ProfileRecordOutcome.NotFound);
            }

            if (found.EmployeeId != employeeId)
            {
                return ProfileRecordResult<LanguageDto>.Failed(ProfileRecordOutcome.WrongEmployee);
            }

            row = found;
        }
        else
        {
            row = new EmployeeLanguage
            {
                Id = Guid.NewGuid(),
                EmployeeId = employeeId,
                Language = request.Language.Trim(),
                CreatedAt = now,
            };

            dbContext.EmployeeLanguages.Add(row);
        }

        row.Language = request.Language.Trim();
        row.Proficiency = request.Proficiency;
        row.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return ProfileRecordResult<LanguageDto>.Ok(Describe(row));
    }

    public async Task<ProfileRecordOutcome> RemoveLanguageAsync(
        Viewer viewer,
        Guid employeeId,
        Guid id,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return ProfileRecordOutcome.NotFound;
        }

        EmployeeLanguage? row = await dbContext.EmployeeLanguages
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (row is null)
        {
            return ProfileRecordOutcome.NotFound;
        }

        if (row.EmployeeId != employeeId)
        {
            return ProfileRecordOutcome.WrongEmployee;
        }

        dbContext.EmployeeLanguages.Remove(row);

        await dbContext.SaveChangesAsync(cancellationToken);

        return ProfileRecordOutcome.Succeeded;
    }

    private static LanguageDto Describe(EmployeeLanguage row) => new()
    {
        Id = row.Id,
        Language = row.Language,
        Proficiency = row.Proficiency,
        UpdatedAt = row.UpdatedAt,
    };

    // ── career aspirations ──────────────────────────────────────────────────

    public async Task<IReadOnlyList<CareerAspirationDto>?> CareerAspirationsAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return null;
        }

        List<EmployeeCareerAspiration> rows = await dbContext.EmployeeCareerAspirations
            .AsNoTracking()
            .Where(row => row.EmployeeId == employeeId)
            .ToListAsync(cancellationToken);

        return
        [
            // Soonest first: what somebody wants within a year is what a
            // development conversation is actually about. In memory for the same
            // reason as the languages above — the timeframe is stored as its name,
            // and alphabetically "ThreeToFiveYears" sorts before "WithinAYear".
            .. rows
                .OrderBy(row => row.Timeframe)
                .ThenByDescending(row => row.UpdatedAt)
                .Select(Describe),
        ];
    }

    public async Task<ProfileRecordResult<CareerAspirationDto>> SaveCareerAspirationAsync(
        Viewer viewer,
        Guid employeeId,
        Guid? id,
        CareerAspirationRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return ProfileRecordResult<CareerAspirationDto>.Failed(ProfileRecordOutcome.NotFound);
        }

        if (string.IsNullOrWhiteSpace(request.Aspiration))
        {
            return ProfileRecordResult<CareerAspirationDto>.Failed(
                ProfileRecordOutcome.TitleRequired);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        EmployeeCareerAspiration row;

        if (id is Guid existing)
        {
            EmployeeCareerAspiration? found = await dbContext.EmployeeCareerAspirations
                .FirstOrDefaultAsync(candidate => candidate.Id == existing, cancellationToken);

            if (found is null)
            {
                return ProfileRecordResult<CareerAspirationDto>.Failed(
                    ProfileRecordOutcome.NotFound);
            }

            if (found.EmployeeId != employeeId)
            {
                return ProfileRecordResult<CareerAspirationDto>.Failed(
                    ProfileRecordOutcome.WrongEmployee);
            }

            row = found;
        }
        else
        {
            row = new EmployeeCareerAspiration
            {
                Id = Guid.NewGuid(),
                EmployeeId = employeeId,
                Aspiration = request.Aspiration.Trim(),
                CreatedAt = now,
            };

            dbContext.EmployeeCareerAspirations.Add(row);
        }

        row.Aspiration = request.Aspiration.Trim();
        row.TargetRole = Trimmed(request.TargetRole);
        row.Timeframe = request.Timeframe;
        row.Mobility = request.Mobility;
        row.DevelopmentNeeds = Trimmed(request.DevelopmentNeeds);
        row.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return ProfileRecordResult<CareerAspirationDto>.Ok(Describe(row));
    }

    public async Task<ProfileRecordOutcome> RemoveCareerAspirationAsync(
        Viewer viewer,
        Guid employeeId,
        Guid id,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return ProfileRecordOutcome.NotFound;
        }

        EmployeeCareerAspiration? row = await dbContext.EmployeeCareerAspirations
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (row is null)
        {
            return ProfileRecordOutcome.NotFound;
        }

        if (row.EmployeeId != employeeId)
        {
            return ProfileRecordOutcome.WrongEmployee;
        }

        dbContext.EmployeeCareerAspirations.Remove(row);

        await dbContext.SaveChangesAsync(cancellationToken);

        return ProfileRecordOutcome.Succeeded;
    }

    private static CareerAspirationDto Describe(EmployeeCareerAspiration row) => new()
    {
        Id = row.Id,
        Aspiration = row.Aspiration,
        TargetRole = row.TargetRole,
        Timeframe = row.Timeframe,
        Mobility = row.Mobility,
        DevelopmentNeeds = row.DevelopmentNeeds,
        UpdatedAt = row.UpdatedAt,
    };

    public async Task<IReadOnlyList<BackgroundCheckDto>?> BackgroundChecksAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return null;
        }

        DateOnly today = await TodayAsync(cancellationToken);

        List<EmployeeBackgroundCheck> rows = await dbContext.EmployeeBackgroundChecks
            .AsNoTracking()
            .Where(row => row.EmployeeId == employeeId)

            // The soonest expiry first, because the list's job is to say what needs
            // renewing. Anything undated sorts last.
            .OrderByDescending(row => row.ExpiresOn == null)
            .ThenBy(row => row.ExpiresOn)
            .ToListAsync(cancellationToken);

        return
        [
            .. rows
                .OrderBy(row => row.ExpiresOn is null)
                .ThenBy(row => row.ExpiresOn)
                .Select(row => Describe(row, today)),
        ];
    }

    public async Task<ProfileRecordResult<BackgroundCheckDto>> SaveBackgroundCheckAsync(
        Viewer viewer,
        Guid employeeId,
        Guid? id,
        BackgroundCheckRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return ProfileRecordResult<BackgroundCheckDto>.Failed(ProfileRecordOutcome.NotFound);
        }

        if (Backwards(request.IssuedOn, request.ExpiresOn))
        {
            return ProfileRecordResult<BackgroundCheckDto>.Failed(
                ProfileRecordOutcome.DatesOutOfOrder);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        EmployeeBackgroundCheck row;

        if (id is Guid existing)
        {
            EmployeeBackgroundCheck? found = await dbContext.EmployeeBackgroundChecks
                .FirstOrDefaultAsync(candidate => candidate.Id == existing, cancellationToken);

            if (found is null)
            {
                return ProfileRecordResult<BackgroundCheckDto>.Failed(
                    ProfileRecordOutcome.NotFound);
            }

            if (found.EmployeeId != employeeId)
            {
                return ProfileRecordResult<BackgroundCheckDto>.Failed(
                    ProfileRecordOutcome.WrongEmployee);
            }

            row = found;
        }
        else
        {
            row = new EmployeeBackgroundCheck
            {
                Id = Guid.NewGuid(),
                EmployeeId = employeeId,
                CreatedAt = now,
            };

            dbContext.EmployeeBackgroundChecks.Add(row);
        }

        row.Kind = request.Kind;
        row.Reference = Trimmed(request.Reference);
        row.Provider = Trimmed(request.Provider);
        row.RequestedOn = request.RequestedOn;
        row.IssuedOn = request.IssuedOn;
        row.ExpiresOn = request.ExpiresOn;
        row.Status = request.Status;
        row.DocumentFileId = request.DocumentFileId;
        row.Notes = Trimmed(request.Notes);
        row.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return ProfileRecordResult<BackgroundCheckDto>.Ok(
            Describe(row, await TodayAsync(cancellationToken)));
    }

    public async Task<ProfileRecordOutcome> RemoveBackgroundCheckAsync(
        Viewer viewer,
        Guid employeeId,
        Guid id,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return ProfileRecordOutcome.NotFound;
        }

        EmployeeBackgroundCheck? row = await dbContext.EmployeeBackgroundChecks
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (row is null)
        {
            return ProfileRecordOutcome.NotFound;
        }

        if (row.EmployeeId != employeeId)
        {
            return ProfileRecordOutcome.WrongEmployee;
        }

        dbContext.EmployeeBackgroundChecks.Remove(row);

        await dbContext.SaveChangesAsync(cancellationToken);

        return ProfileRecordOutcome.Succeeded;
    }

    // ── preferences ─────────────────────────────────────────────────────────

    public async Task<PreferencesDto?> PreferencesAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return null;
        }

        EmployeePreferences? row = await dbContext.EmployeePreferences
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.EmployeeId == employeeId, cancellationToken);

        // Defaults rather than nothing for somebody who has never opened the screen.
        // An empty response would render the form blank instead of showing what
        // currently applies to them.
        return row is null
            ? new PreferencesDto
            {
                EmployeeId = employeeId,
                EmailNotifications = true,
                SmsNotifications = false,
                PushNotifications = true,
                ShareBirthday = false,
                ShareWorkAnniversary = false,
                Saved = false,
            }
            : Describe(row);
    }

    public async Task<ProfileRecordResult<PreferencesDto>> SavePreferencesAsync(
        Viewer viewer,
        Guid employeeId,
        PreferencesRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return ProfileRecordResult<PreferencesDto>.Failed(ProfileRecordOutcome.NotFound);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        EmployeePreferences? row = await dbContext.EmployeePreferences
            .FirstOrDefaultAsync(candidate => candidate.EmployeeId == employeeId, cancellationToken);

        if (row is null)
        {
            row = new EmployeePreferences
            {
                Id = Guid.NewGuid(),
                EmployeeId = employeeId,
                CreatedAt = now,
            };

            dbContext.EmployeePreferences.Add(row);
        }

        row.Language = Trimmed(request.Language);
        row.TimeZoneId = Trimmed(request.TimeZoneId);
        row.EmailNotifications = request.EmailNotifications;
        row.SmsNotifications = request.SmsNotifications;
        row.PushNotifications = request.PushNotifications;
        row.ShareBirthday = request.ShareBirthday;
        row.ShareWorkAnniversary = request.ShareWorkAnniversary;
        row.Pronouns = Trimmed(request.Pronouns);
        row.DietaryRequirements = Trimmed(request.DietaryRequirements);
        row.AccessibilityNeeds = Trimmed(request.AccessibilityNeeds);
        row.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return ProfileRecordResult<PreferencesDto>.Ok(Describe(row));
    }

    // ── guarantors ──────────────────────────────────────────────────────────

    public async Task<ProfileRecordResult<IReadOnlyList<GuarantorRecordDto>>> SaveGuarantorsAsync(
        Viewer viewer,
        Guid employeeId,
        IReadOnlyList<GuarantorRecordRequest> guarantors,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return ProfileRecordResult<IReadOnlyList<GuarantorRecordDto>>.Failed(
                ProfileRecordOutcome.NotFound);
        }

        // Two is the form's own limit and the limit the ID documents are filed against.
        if (guarantors.Count > 2)
        {
            return ProfileRecordResult<IReadOnlyList<GuarantorRecordDto>>.Failed(
                ProfileRecordOutcome.TooManyGuarantors);
        }

        HashSet<int> positions = [];

        foreach (GuarantorRecordRequest guarantor in guarantors)
        {
            if (string.IsNullOrWhiteSpace(guarantor.Name)
                || string.IsNullOrWhiteSpace(guarantor.Relationship))
            {
                return ProfileRecordResult<IReadOnlyList<GuarantorRecordDto>>.Failed(
                    ProfileRecordOutcome.GuarantorNameRequired);
            }

            // Two at the same position would leave their ID documents matched to the
            // wrong people, which is the one thing the position exists to prevent.
            if (!positions.Add(guarantor.Position))
            {
                return ProfileRecordResult<IReadOnlyList<GuarantorRecordDto>>.Failed(
                    ProfileRecordOutcome.DuplicatePosition);
            }
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        // Replaced wholesale. There are at most two and a partial update is how a
        // guarantor's name comes to sit against somebody else's passport.
        List<Guarantor> existing = await dbContext.Guarantors
            .Where(row => row.EmployeeId == employeeId)
            .ToListAsync(cancellationToken);

        dbContext.Guarantors.RemoveRange(existing);

        List<Guarantor> written = [];

        foreach (GuarantorRecordRequest guarantor in guarantors.OrderBy(row => row.Position))
        {
            Guarantor row = new()
            {
                Id = Guid.NewGuid(),
                EmployeeId = employeeId,

                // No onboarding record: these were written against the employee, and
                // claiming an onboarding run that did not capture them would be a lie
                // about where they came from.
                OnboardingRecordId = null,
                Position = guarantor.Position,
                Name = guarantor.Name.Trim(),
                Relationship = guarantor.Relationship.Trim(),
                Occupation = Trimmed(guarantor.Occupation),
                Address = Trimmed(guarantor.Address),
                Phone = Trimmed(guarantor.Phone),
                CreatedAt = now,
                UpdatedAt = now,
            };

            dbContext.Guarantors.Add(row);
            written.Add(row);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return ProfileRecordResult<IReadOnlyList<GuarantorRecordDto>>.Ok(
            [.. written.Select(Describe)]);
    }

    // ── timeline ────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<TimelineEntryDto>?> TimelineAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        if (!await CanSeeAsync(viewer, employeeId, cancellationToken))
        {
            return null;
        }

        List<TimelineEntryDto> entries = [];

        var person = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employee.Id == employeeId)
            .Select(employee => new
            {
                employee.StartDate,
                employee.DateOfLeaving,
                employee.JobTitle,
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (person is null)
        {
            return null;
        }

        if (person.StartDate is DateOnly joined)
        {
            entries.Add(new TimelineEntryDto
            {
                On = joined,
                Kind = TimelineEventKind.Joined,
                Title = "Joined the company",
                Detail = person.JobTitle,
            });
        }

        if (person.DateOfLeaving is DateOnly left)
        {
            entries.Add(new TimelineEntryDto
            {
                On = left,
                Kind = TimelineEventKind.Left,
                Title = "Left the company",
            });
        }

        await AddContractsAsync(entries, employeeId, cancellationToken);
        await AddReviewsAsync(entries, employeeId, cancellationToken);
        await AddLeaveAsync(entries, employeeId, cancellationToken);
        await AddSicknessAsync(entries, employeeId, cancellationToken);
        await AddRecordsAsync(entries, employeeId, cancellationToken);

        // Newest first, which is how anybody reads a history.
        return [.. entries.OrderByDescending(entry => entry.On).ThenBy(entry => entry.Kind)];
    }

    private async Task AddContractsAsync(
        List<TimelineEntryDto> entries,
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        List<Contract> contracts = await dbContext.Contracts
            .AsNoTracking()
            .Where(contract => contract.EmployeeId == employeeId)
            .ToListAsync(cancellationToken);

        foreach (Contract contract in contracts)
        {
            entries.Add(new TimelineEntryDto
            {
                On = contract.StartDate,
                Kind = TimelineEventKind.ContractStarted,
                Title = "Contract started",

                // The contract's own title, never its salary. A timeline is read by
                // managers, and pay is gated elsewhere on purpose.
                Detail = contract.Title,
                SubjectId = contract.Id,
            });

            if (contract.EndDate is DateOnly ends)
            {
                entries.Add(new TimelineEntryDto
                {
                    On = ends,
                    Kind = TimelineEventKind.ContractEnded,
                    Title = "Contract ended",
                    SubjectId = contract.Id,
                });
            }
        }
    }

    private async Task AddReviewsAsync(
        List<TimelineEntryDto> entries,
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        var reviews = await dbContext.PerformanceReviews
            .AsNoTracking()
            .Where(review => review.EmployeeId == employeeId && review.ArchivedAt == null)
            .Select(review => new
            {
                review.Id,
                review.CompletedAt,
                review.DueDate,
                review.Period,
                review.ReviewType,
            })
            .ToListAsync(cancellationToken);

        foreach (var review in reviews)
        {
            // The day it was finished where it has been, the due date otherwise: an
            // unfinished review still belongs somewhere on the history, and putting it
            // at its due date is where somebody would look for it.
            DateOnly on = review.CompletedAt is DateTimeOffset completed
                ? DateOnly.FromDateTime(completed.UtcDateTime)
                : review.DueDate;

            entries.Add(new TimelineEntryDto
            {
                On = on,
                Kind = TimelineEventKind.PerformanceReview,
                Title = $"{review.ReviewType} review",
                Detail = review.Period,
                SubjectId = review.Id,
            });
        }
    }

    private async Task AddLeaveAsync(
        List<TimelineEntryDto> entries,
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        // Approved leave only. A rejected request is not something that happened to
        // somebody, and a pending one has not happened yet.
        var leave = await dbContext.LeaveRequests
            .AsNoTracking()
            .Where(request => request.EmployeeId == employeeId
                && request.Status == LeaveRequestStatus.Approved)
            .Join(
                dbContext.LeaveTypes,
                request => request.LeaveTypeId,
                type => type.Id,
                (request, type) => new
                {
                    request.Id,
                    request.StartDate,
                    request.EndDate,
                    request.TotalDays,
                    TypeName = type.Name,
                })
            .ToListAsync(cancellationToken);

        foreach (var row in leave)
        {
            entries.Add(new TimelineEntryDto
            {
                On = row.StartDate,
                Kind = TimelineEventKind.Leave,
                Title = row.TypeName,
                Detail = row.StartDate == row.EndDate
                    ? $"{row.TotalDays:0.#} day"
                    : $"{row.StartDate:dd MMM} to {row.EndDate:dd MMM}, {row.TotalDays:0.#} days",
                SubjectId = row.Id,
            });
        }
    }

    private async Task AddSicknessAsync(
        List<TimelineEntryDto> entries,
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        var absences = await dbContext.SicknessRecords
            .AsNoTracking()
            .Where(record => record.EmployeeId == employeeId
                && record.ApprovalStatus != SicknessApprovalStatus.Rejected
                && record.ApprovalStatus != SicknessApprovalStatus.Cancelled)
            .Select(record => new { record.Id, record.StartDate, record.EndDate })
            .ToListAsync(cancellationToken);

        foreach (var absence in absences)
        {
            entries.Add(new TimelineEntryDto
            {
                On = absence.StartDate,
                Kind = TimelineEventKind.SicknessAbsence,

                // Always "Sickness absence" and never the reason, for everybody
                // including the person it is about. The same rule the calendar and the
                // register already follow: a manager reading a colleague's diagnosis off
                // a timeline is the defect this prevents.
                Title = "Sickness absence",
                Detail = absence.EndDate is DateOnly end && end != absence.StartDate
                    ? $"{absence.StartDate:dd MMM} to {end:dd MMM}"
                    : null,
                SubjectId = absence.Id,
            });
        }
    }

    private async Task AddRecordsAsync(
        List<TimelineEntryDto> entries,
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        var qualifications = await dbContext.EmployeeQualifications
            .AsNoTracking()
            .Where(row => row.EmployeeId == employeeId && row.AwardedOn != null)
            .Select(row => new { row.Id, row.Title, row.Institution, row.AwardedOn })
            .ToListAsync(cancellationToken);

        foreach (var row in qualifications)
        {
            entries.Add(new TimelineEntryDto
            {
                On = row.AwardedOn!.Value,
                Kind = TimelineEventKind.Qualification,
                Title = row.Title,
                Detail = row.Institution,
                SubjectId = row.Id,
            });
        }

        var checks = await dbContext.EmployeeBackgroundChecks
            .AsNoTracking()
            .Where(row => row.EmployeeId == employeeId && row.IssuedOn != null)
            .Select(row => new { row.Id, row.Kind, row.IssuedOn })
            .ToListAsync(cancellationToken);

        foreach (var row in checks)
        {
            entries.Add(new TimelineEntryDto
            {
                On = row.IssuedOn!.Value,
                Kind = TimelineEventKind.BackgroundCheck,
                Title = row.Kind.ToString(),
                SubjectId = row.Id,
            });
        }
    }

    // ── shared ──────────────────────────────────────────────────────────────

    // Reachable and real. Checked together because the two have to answer the same way:
    // telling somebody an id exists but is none of their business is itself a fact about
    // the directory.
    private async Task<bool> CanSeeAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken) =>
        await reach.ReachesAsync(viewer, employeeId, cancellationToken)
        && await dbContext.Employees
            .AnyAsync(employee => employee.Id == employeeId, cancellationToken);

    private static bool Backwards(DateOnly? from, DateOnly? to) =>
        from is DateOnly start && to is DateOnly end && end < start;

    private QualificationDto Describe(EmployeeQualification row, DateOnly today) => new()
    {
        Id = row.Id,
        EmployeeId = row.EmployeeId,
        Kind = row.Kind,
        Title = row.Title,
        Institution = row.Institution,
        FieldOfStudy = row.FieldOfStudy,
        Grade = row.Grade,
        AwardedOn = row.AwardedOn,
        ExpiresOn = row.ExpiresOn,
        Verification = row.Verification,
        Expired = ProfileRecords.HasExpired(row.ExpiresOn, today),
        ExpiringSoon = ProfileRecords.ExpiresSoon(row.ExpiresOn, today, ExpirySoonDays),
        DocumentFileId = row.DocumentFileId,
        Notes = row.Notes,
    };

    private static BackgroundCheckDto Describe(EmployeeBackgroundCheck row, DateOnly today) =>
        new()
        {
            Id = row.Id,
            EmployeeId = row.EmployeeId,
            Kind = row.Kind,
            Reference = row.Reference,
            Provider = row.Provider,
            RequestedOn = row.RequestedOn,
            IssuedOn = row.IssuedOn,
            ExpiresOn = row.ExpiresOn,
            Status = ProfileRecords.StatusOn(row.Status, row.ExpiresOn, today),
            StoredStatus = row.Status,
            ExpiringSoon = ProfileRecords.ExpiresSoon(row.ExpiresOn, today, ExpirySoonDays),
            DocumentFileId = row.DocumentFileId,
            Notes = row.Notes,
        };

    private static PreferencesDto Describe(EmployeePreferences row) => new()
    {
        EmployeeId = row.EmployeeId,
        Language = row.Language,
        TimeZoneId = row.TimeZoneId,
        EmailNotifications = row.EmailNotifications,
        SmsNotifications = row.SmsNotifications,
        PushNotifications = row.PushNotifications,
        ShareBirthday = row.ShareBirthday,
        ShareWorkAnniversary = row.ShareWorkAnniversary,
        Pronouns = row.Pronouns,
        DietaryRequirements = row.DietaryRequirements,
        AccessibilityNeeds = row.AccessibilityNeeds,
        Saved = true,
    };

    private static GuarantorRecordDto Describe(Guarantor row) => new()
    {
        Id = row.Id,
        Position = row.Position,
        Name = row.Name,
        Relationship = row.Relationship,
        Occupation = row.Occupation,
        Address = row.Address,
        Phone = row.Phone,
    };

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // The tenant's own day, because an expiry is judged against the company's today and
    // not UTC's — a check lapsing at midnight in Lagos should read as lapsed there.
    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return TenantClock.DayOf(timeProvider.GetUtcNow(), settings?.TimeZoneId);
    }
}
