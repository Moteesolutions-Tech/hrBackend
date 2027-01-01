using System.Net.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Recruitment;
using Motee.Application.Tenancy;
using Motee.Application.Workflows;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;
using Motee.Domain.Tenants;
using Motee.Domain.Workflows;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Recruitment;

// Applicants and their progress.
//
// Moving somebody is the only operation here with real rules behind it, and
// they live in RecruitmentPipeline rather than in this file. That is so the
// board, the stage table and anything else that moves a candidate all ask the
// same question — a gate enforced inside one screen's handler is a gate
// drag-and-drop walks straight past.
internal sealed class CandidateService(
    MoteeDbContext dbContext,
    IEmployeeInvitationService invitations,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    IWorkflowTrigger workflows,
    InternalApplicationMirror internalApplications,
    TimeProvider timeProvider) : ICandidateService
{
    private const int MinScore = 1;

    private const int MaxScore = 5;

    public async Task<PagedResult<CandidateDto>> ListAsync(
        CandidateQuery query,
        CancellationToken cancellationToken = default)
    {
        IQueryable<Candidate> source = dbContext.Candidates.AsNoTracking();

        if (query.VacancyId is Guid vacancyId)
        {
            source = source.Where(candidate => candidate.VacancyId == vacancyId);
        }

        if (query.Stage is CandidateStage stage)
        {
            source = source.Where(candidate => candidate.Stage == stage);
        }

        if (query.Status is CandidateStatus status)
        {
            source = source.Where(candidate => candidate.Status == status);
        }

        if (query.Rating is int rating)
        {
            source = source.Where(candidate => candidate.Rating == rating);
        }

        // ILike with no wildcards is a case-insensitive exact match, which is what a
        // chosen label wants — "LinkedIn" should not also match "LinkedIn Referral".
        if (!string.IsNullOrWhiteSpace(query.Source))
        {
            string label = query.Source.Trim();

            source = source.Where(candidate => candidate.Source != null
                && EF.Functions.ILike(candidate.Source, label));
        }

        if (query.OwnerEmployeeId is Guid ownerId)
        {
            source = source.Where(candidate => candidate.OwnerEmployeeId == ownerId);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            string term = query.Search.Trim();

            source = source.Where(candidate =>
                EF.Functions.ILike(candidate.FirstName, $"%{term}%")
                    || EF.Functions.ILike(candidate.LastName, $"%{term}%")
                    || EF.Functions.ILike(candidate.Email, $"%{term}%"));
        }

        int total = await source.CountAsync(cancellationToken);

        List<Candidate> page = await source
            .OrderByDescending(candidate => candidate.AppliedAt)
            .Skip(query.Skip)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<CandidateDto>
        {
            Items = await DescribeAsync(page, cancellationToken),
            Page = query.Page,
            PageSize = query.PageSize,
            TotalItems = total,
        };
    }

    public async Task<CandidateDto?> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        Candidate? candidate = await dbContext.Candidates
            .AsNoTracking()
            .FirstOrDefaultAsync(found => found.Id == id, cancellationToken);

        return candidate is null ? null : (await DescribeAsync([candidate], cancellationToken))[0];
    }

    public async Task<CandidateResult> CreateAsync(
        CandidateRequest request,
        CancellationToken cancellationToken = default)
    {
        if (Validate(request) is CandidateOutcome problem)
        {
            return CandidateResult.Failed(problem);
        }

        Vacancy? vacancy = await dbContext.Vacancies
            .AsNoTracking()
            .FirstOrDefaultAsync(
                found => found.Id == request.VacancyId, cancellationToken);

        if (vacancy is null)
        {
            return CandidateResult.Failed(CandidateOutcome.VacancyNotFound);
        }

        DateOnly today = await TodayAsync(cancellationToken);

        // Checked against the derived status, not the column: a vacancy that
        // has quietly filled every opening is no longer taking applications,
        // and nothing writes that to the row.
        List<Candidate> existing = await dbContext.Candidates
            .Where(candidate => candidate.VacancyId == vacancy.Id)
            .ToListAsync(cancellationToken);

        VacancyStatus status = Vacancies.Derive(
            vacancy.Status, vacancy.Openings, existing);

        if (!Vacancies.IsRecruiting(status) || Vacancies.HasExpired(vacancy, today))
        {
            return CandidateResult.Failed(CandidateOutcome.NotAcceptingApplications);
        }

        string email = request.Email.Trim();

        // Their first application is the one carrying the history. The unique
        // index holds this too — two tabs are faster than a read followed by a
        // write — but refusing here gives a reason rather than a constraint
        // violation.
        if (existing.Any(candidate =>
                string.Equals(candidate.Email, email, StringComparison.OrdinalIgnoreCase)))
        {
            return CandidateResult.Failed(CandidateOutcome.AlreadyApplied);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        Candidate applicant = new()
        {
            Id = Guid.NewGuid(),
            VacancyId = vacancy.Id,
            FirstName = request.FirstName.Trim(),
            LastName = request.LastName.Trim(),
            Email = email,
            Phone = request.Phone?.Trim(),
            Source = request.Source?.Trim(),
            Rating = request.Rating,
            Skills = [.. request.Skills ?? []],
            ExperienceSummary = request.ExperienceSummary?.Trim(),
            Notes = request.Notes?.Trim(),
            LinkedIn = request.LinkedIn?.Trim(),
            CvFileId = request.CvFileId,
            CoverLetterFileId = request.CoverLetterFileId,

            // Falls to the vacancy's recruiter rather than to nobody. An
            // unowned applicant is one nobody is answerable for, and "who is
            // chasing Chidi?" then has no answer.
            OwnerEmployeeId = request.OwnerEmployeeId ?? vacancy.RecruiterId,

            Stage = CandidateStage.Applicants,
            Status = CandidateStatus.Active,
            AppliedAt = now,
            UpdatedAt = now,
        };

        dbContext.Candidates.Add(applicant);
        await dbContext.SaveChangesAsync(cancellationToken);

        return CandidateResult.Ok((await DescribeAsync([applicant], cancellationToken))[0]);
    }

    public async Task<CandidateResult> UpdateAsync(
        Guid id,
        CandidateRequest request,
        CancellationToken cancellationToken = default)
    {
        Candidate? candidate = await FindAsync(id, cancellationToken);

        if (candidate is null)
        {
            return CandidateResult.Failed(CandidateOutcome.NotFound);
        }

        if (Validate(request) is CandidateOutcome problem)
        {
            return CandidateResult.Failed(problem);
        }

        candidate.FirstName = request.FirstName.Trim();
        candidate.LastName = request.LastName.Trim();
        candidate.Email = request.Email.Trim();
        candidate.Phone = request.Phone?.Trim();
        candidate.Source = request.Source?.Trim();
        candidate.Rating = request.Rating;
        candidate.Skills = [.. request.Skills ?? []];
        candidate.ExperienceSummary = request.ExperienceSummary?.Trim();
        candidate.Notes = request.Notes?.Trim();
        candidate.LinkedIn = request.LinkedIn?.Trim();
        candidate.CvFileId = request.CvFileId;
        candidate.CoverLetterFileId = request.CoverLetterFileId;

        if (request.OwnerEmployeeId is Guid owner)
        {
            candidate.OwnerEmployeeId = owner;
        }

        // Not touched. UpdatedAt means "when did they last move", because that
        // is what the board's "nine days in this stage" is read from —
        // correcting a typo in somebody's phone number must not make them look
        // freshly chased.
        await dbContext.SaveChangesAsync(cancellationToken);

        return CandidateResult.Ok((await DescribeAsync([candidate], cancellationToken))[0]);
    }

    public async Task<MoveRefusal> CanMoveAsync(
        Guid id,
        CandidateStage to,
        CancellationToken cancellationToken = default)
    {
        Candidate? candidate = await dbContext.Candidates
            .AsNoTracking()
            .FirstOrDefaultAsync(found => found.Id == id, cancellationToken);

        return candidate is null
            ? MoveRefusal.AlreadyThere
            : await RefusalAsync(candidate, to, cancellationToken);
    }

    public async Task<CandidateResult> MoveAsync(
        Guid id,
        CandidateStage to,
        CancellationToken cancellationToken = default)
    {
        Candidate? candidate = await FindAsync(id, cancellationToken);

        if (candidate is null)
        {
            return CandidateResult.Failed(CandidateOutcome.NotFound);
        }

        if (await RefusalAsync(candidate, to, cancellationToken) is var refusal
            && refusal != MoveRefusal.None)
        {
            return CandidateResult.Refused(refusal);
        }

        candidate.Stage = to;
        candidate.UpdatedAt = timeProvider.GetUtcNow();

        // Before the save, so an applicant who is staff and the application they are
        // watching cannot end up disagreeing about where they stand.
        await internalApplications.ReflectAsync(candidate, cancellationToken);

        await dbContext.SaveChangesAsync(cancellationToken);

        return CandidateResult.Ok((await DescribeAsync([candidate], cancellationToken))[0]);
    }

    public async Task<CandidateResult> RejectAsync(
        Guid id,
        string reason,
        CancellationToken cancellationToken = default)
    {
        Candidate? candidate = await FindAsync(id, cancellationToken);

        if (candidate is null)
        {
            return CandidateResult.Failed(CandidateOutcome.NotFound);
        }

        // A rejection with no reason is one nobody can answer a question about
        // six months later, and "why did we turn them down" is a question that
        // gets asked.
        if (string.IsNullOrWhiteSpace(reason))
        {
            return CandidateResult.Failed(CandidateOutcome.ReasonRequired);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        // The stage is left exactly where it was. Rejected at offer and
        // rejected on sight are different facts about the same process, and
        // collapsing them loses the funnel.
        candidate.Status = CandidateStatus.Rejected;
        candidate.RejectionReason = reason.Trim();
        candidate.RejectedAt = now;
        candidate.UpdatedAt = now;

        await internalApplications.ReflectAsync(candidate, cancellationToken);

        await dbContext.SaveChangesAsync(cancellationToken);

        return CandidateResult.Ok((await DescribeAsync([candidate], cancellationToken))[0]);
    }

    public async Task<CandidateResult> RestoreAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        Candidate? candidate = await FindAsync(id, cancellationToken);

        if (candidate is null)
        {
            return CandidateResult.Failed(CandidateOutcome.NotFound);
        }

        if (candidate.Status != CandidateStatus.Rejected)
        {
            return CandidateResult.Failed(CandidateOutcome.NotRejected);
        }

        candidate.Status = CandidateStatus.Active;
        candidate.RejectionReason = null;
        candidate.RejectedAt = null;
        candidate.UpdatedAt = timeProvider.GetUtcNow();

        await internalApplications.ReflectAsync(candidate, cancellationToken);

        await dbContext.SaveChangesAsync(cancellationToken);

        return CandidateResult.Ok((await DescribeAsync([candidate], cancellationToken))[0]);
    }

    public async Task<CandidateResult> AssignOwnerAsync(
        Guid id,
        Guid? ownerEmployeeId,
        CancellationToken cancellationToken = default)
    {
        Candidate? candidate = await FindAsync(id, cancellationToken);

        if (candidate is null)
        {
            return CandidateResult.Failed(CandidateOutcome.NotFound);
        }

        candidate.OwnerEmployeeId = ownerEmployeeId;

        await dbContext.SaveChangesAsync(cancellationToken);

        return CandidateResult.Ok((await DescribeAsync([candidate], cancellationToken))[0]);
    }

    // ── evidence ────────────────────────────────────────────────────────────

    public async Task<CandidateResult> ScoreAsync(
        Guid id,
        ScorecardRequest request,
        CancellationToken cancellationToken = default)
    {
        Candidate? candidate = await FindAsync(id, cancellationToken);

        if (candidate is null)
        {
            return CandidateResult.Failed(CandidateOutcome.NotFound);
        }

        if (request.Criteria.Count == 0)
        {
            return CandidateResult.Failed(CandidateOutcome.CriteriaRequired);
        }

        if (request.Criteria.Any(
                criterion => criterion.Score is < MinScore or > MaxScore))
        {
            return CandidateResult.Failed(CandidateOutcome.ScoreOutOfRange);
        }

        Scorecard scorecard = new()
        {
            Id = Guid.NewGuid(),
            CandidateId = candidate.Id,
            InterviewId = request.InterviewId,
            ByEmployeeId = await AuthorAsync(cancellationToken),

            // Kept beside the id so a scorecard still says who wrote it after
            // that person has left and their employee row has gone.
            ByName = await AuthorNameAsync(cancellationToken),

            Criteria = [.. request.Criteria],
            Recommendation = request.Recommendation,
            Comment = request.Comment?.Trim(),
            CreatedAt = timeProvider.GetUtcNow(),
        };

        dbContext.Scorecards.Add(scorecard);

        // Rating the interview is what Interviewed means, so the recruiter does
        // not then have to drag the card to say so. Passed in as pending
        // because the gate asks whether anybody has scored them, and the answer
        // is the row above, which is not saved yet.
        if (await AdvanceAsync(
                candidate,
                CandidateStage.Interviewed,
                cancellationToken,
                pendingScorecards: [scorecard]) is var refusal
            && refusal != MoveRefusal.None)
        {
            return CandidateResult.Refused(refusal);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return CandidateResult.Ok((await DescribeAsync([candidate], cancellationToken))[0]);
    }

    public async Task<CandidateResult> SendOfferAsync(
        Guid id,
        OfferRequest request,
        CancellationToken cancellationToken = default)
    {
        Candidate? candidate = await FindAsync(id, cancellationToken);

        if (candidate is null)
        {
            return CandidateResult.Failed(CandidateOutcome.NotFound);
        }

        // Two live offers is two different numbers the candidate could be
        // holding, and no way to say which one they accepted.
        bool outstanding = await dbContext.CandidateOffers
            .AnyAsync(
                offer => offer.CandidateId == id && offer.Status == OfferStatus.Sent,
                cancellationToken);

        if (outstanding)
        {
            return CandidateResult.Failed(CandidateOutcome.OfferOutstanding);
        }

        CandidateOffer offer = new()
        {
            Id = Guid.NewGuid(),
            CandidateId = candidate.Id,
            Status = OfferStatus.Sent,
            Salary = request.Salary,
            Currency = request.Currency?.Trim().ToUpperInvariant(),
            StartDate = request.StartDate,
            Notes = request.Notes?.Trim(),
            AttachmentFileId = request.AttachmentFileId,
            SentAt = timeProvider.GetUtcNow(),
        };

        dbContext.CandidateOffers.Add(offer);

        // Somebody holding an offer is at Offer, whatever the board said a
        // moment ago — including a candidate still under Applicants, which is
        // unusual rather than incoherent and is why actions may cross a stage.
        if (await AdvanceAsync(
                candidate,
                CandidateStage.Offer,
                cancellationToken,
                pendingOffers: [offer]) is var refusal
            && refusal != MoveRefusal.None)
        {
            return CandidateResult.Refused(refusal);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return CandidateResult.Ok((await DescribeAsync([candidate], cancellationToken))[0]);
    }

    public async Task<CandidateResult> RespondToOfferAsync(
        Guid candidateId,
        Guid offerId,
        OfferResponseRequest request,
        CancellationToken cancellationToken = default)
    {
        Candidate? candidate = await FindAsync(candidateId, cancellationToken);

        if (candidate is null)
        {
            return CandidateResult.Failed(CandidateOutcome.NotFound);
        }

        CandidateOffer? offer = await dbContext.CandidateOffers.FirstOrDefaultAsync(
            found => found.Id == offerId && found.CandidateId == candidateId,
            cancellationToken);

        if (offer is null)
        {
            return CandidateResult.Failed(CandidateOutcome.OfferNotFound);
        }

        // Sent is where an offer starts, not something a candidate can reply.
        if (request.Status == OfferStatus.Sent)
        {
            return CandidateResult.Failed(CandidateOutcome.NotAnAnswer);
        }

        // Answering twice would overwrite the first answer and its timestamp,
        // which is the record of what the candidate actually said and when.
        if (!Offers.CanRespond(offer.Status))
        {
            return CandidateResult.Failed(CandidateOutcome.OfferAlreadyAnswered);
        }

        offer.Status = request.Status;
        offer.ResponseNote = request.ResponseNote?.Trim();
        offer.RespondedAt = timeProvider.GetUtcNow();
        offer.RespondedByUserId = UserId();

        // Saying yes is the hire. Declining moves nobody: they stay at Offer so
        // a fresh offer can be sent without first resurrecting them from a
        // rejection.
        //
        // The answered offer goes in as pending because it is tracked and
        // modified here, while the gate's own query reads untracked rows and
        // would still see it as merely Sent.
        if (request.Status == OfferStatus.Accepted
            && await AdvanceAsync(
                candidate,
                CandidateStage.Hired,
                cancellationToken,
                pendingOffers: [offer]) is var refusal
            && refusal != MoveRefusal.None)
        {
            return CandidateResult.Refused(refusal);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        // Saying yes is the hire, and the hire is what starts pre-employment: contract
        // out, references taken, equipment ordered. Fired here rather than at
        // send-to-onboarding so it happens whether or not the company has asked for
        // onboarding to follow automatically — acceptance always precedes the handover,
        // and the run service is idempotent per subject, so the later step finds the run
        // already there rather than starting a second.
        if (candidate.Stage == CandidateStage.Hired && request.Status == OfferStatus.Accepted)
        {
            await StartPreboardingAsync(candidate, cancellationToken);
        }

        // Onboarding, for companies that asked for it to follow automatically.
        //
        // After the save, and never undoing it. The acceptance and the hire are
        // the candidate's decision and are now facts; onboarding is an
        // administrative consequence that can fail for reasons that have
        // nothing to do with either — a vacancy with no department being the
        // common one. Rolling the hire back because the department box was
        // empty would be the product second-guessing a decision a person made.
        //
        // The refusal rides on the response instead, so the screen can say
        // "Hired, onboarding not started: the vacancy has no department" and
        // the recruiter fixes the one thing that is wrong.
        if (candidate.Stage == CandidateStage.Hired
            && request.Status == OfferStatus.Accepted
            && await AutoOnboardsAsync(cancellationToken))
        {
            CandidateResult started = await SendToOnboardingAsync(
                candidateId, workEmail: null, cancellationToken);

            // Re-read, because the handover sets CreatedEmployeeId and the
            // client wants the new employee's id in the same response.
            return CandidateResult.Ok(
                (await DescribeAsync([candidate], cancellationToken))[0] with
                {
                    OnboardingStarted = started.Succeeded,
                    OnboardingRefusal = started.Succeeded
                        ? null
                        : started.Outcome.ToString(),
                });
        }

        return CandidateResult.Ok((await DescribeAsync([candidate], cancellationToken))[0]);
    }

    // The pre-employment work a signed acceptance implies.
    //
    // The candidate is the subject, not the employee: there is no employee yet, and
    // whether there ever is depends on a setting. Anchored to the vacancy's target start
    // date, because preboarding offsets are written relative to day one — "references by
    // day minus 10" is ten days before they start, not ten days before today.
    private async Task StartPreboardingAsync(
        Candidate candidate,
        CancellationToken cancellationToken)
    {
        Posting? posting = await dbContext.Vacancies
            .AsNoTracking()
            .Where(vacancy => vacancy.Id == candidate.VacancyId)
            .Select(vacancy => new Posting(
                vacancy.DepartmentId, vacancy.EmploymentType, vacancy.TargetStartDate))
            .FirstOrDefaultAsync(cancellationToken);

        await workflows.FireAsync(
            new FireWorkflowRequest
            {
                On = WorkflowTriggerEvent.PreboardingInitiated,
                SubjectKind = RunSubjectKind.Candidate,
                SubjectId = candidate.Id,
                SubjectName = candidate.FullName.Trim(),
                AnchorOn = posting?.TargetStartDate,
                DepartmentId = posting?.DepartmentId,
                EmploymentType = posting?.EmploymentType,
                Context = WorkflowFacts.For(posting?.EmploymentType),
            },
            cancellationToken);
    }

    private sealed record Posting(
        Guid? DepartmentId,
        EmploymentType EmploymentType,
        DateOnly? TargetStartDate);

    // Off unless the company has asked for it, and off when nobody has ever
    // opened the setting — which is every company until they do.
    private async Task<bool> AutoOnboardsAsync(CancellationToken cancellationToken) =>
        await dbContext.RecruitmentSettings
            .AsNoTracking()
            .Select(settings => settings.AutoOnboardOnAccept)
            .FirstOrDefaultAsync(cancellationToken);

    // ── the handoff ─────────────────────────────────────────────────────────

    public async Task<CandidateResult> SendToOnboardingAsync(
        Guid id,
        string? workEmail = null,
        CancellationToken cancellationToken = default)
    {
        Candidate? candidate = await FindAsync(id, cancellationToken);

        if (candidate is null)
        {
            return CandidateResult.Failed(CandidateOutcome.NotFound);
        }

        // Returned rather than quietly done again. The stage table and the
        // candidate drawer both offer this, and a second employee record is a
        // real person duplicated on the payroll.
        if (candidate.CreatedEmployeeId is not null)
        {
            return CandidateResult.Failed(CandidateOutcome.AlreadyOnboarding);
        }

        // The pipeline's gates already guard the way into Hired, so this only
        // fires when a caller skips the board entirely — which is exactly the
        // case worth refusing.
        if (candidate.Stage != CandidateStage.Hired)
        {
            return CandidateResult.Failed(CandidateOutcome.NotHired);
        }

        Vacancy? vacancy = await dbContext.Vacancies
            .AsNoTracking()
            .FirstOrDefaultAsync(
                found => found.Id == candidate.VacancyId, cancellationToken);

        if (vacancy is null)
        {
            return CandidateResult.Failed(CandidateOutcome.VacancyNotFound);
        }

        if (vacancy.DepartmentId is not Guid departmentId)
        {
            return CandidateResult.Failed(CandidateOutcome.DepartmentRequired);
        }

        // The whole offer, not only its date. The salary and the signed letter
        // were already stored on it and were dropped at this handover, so HR
        // retyped a figure the product had and attached a letter it was holding.
        CandidateOffer? accepted = await dbContext.CandidateOffers
            .AsNoTracking()
            .Where(offer => offer.CandidateId == candidate.Id
                && offer.Status == OfferStatus.Accepted)
            .OrderByDescending(offer => offer.SentAt)
            .FirstOrDefaultAsync(cancellationToken);

        // The accepted offer's date is what the candidate agreed to. The
        // vacancy's target date is only ever what HR hoped for, so it is the
        // fallback rather than the answer.
        DateOnly? startDate = accepted?.StartDate ?? vacancy.TargetStartDate;

        // Named for whoever opens the employee's documents, because a file id
        // tells them nothing. Only the ones that exist: a candidate who applied
        // without a cover letter should not get an empty entry for one.
        List<InviteDocument> documents = [];

        if (candidate.CvFileId is Guid cv)
        {
            documents.Add(new InviteDocument { FileId = cv, Name = "CV" });
        }

        if (candidate.CoverLetterFileId is Guid letter)
        {
            documents.Add(new InviteDocument { FileId = letter, Name = "Cover letter" });
        }

        if (accepted?.AttachmentFileId is Guid signed)
        {
            documents.Add(new InviteDocument { FileId = signed, Name = "Offer letter" });
        }

        // The invitation and the candidate's link to it commit together. InviteAsync
        // is atomic in itself, and a failure between it returning and the line below
        // would still leave an employee nothing points at — a hired candidate the board
        // offers to send to onboarding again, and an employee record already holding
        // their email.
        await using IDbContextTransaction transaction =
            await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // Creates the employee, issues the join token and ensures the
        // onboarding record, in that order and in one call. Nothing here
        // rebuilds any of that: a second path to creating an employee is a
        // second set of rules about what an employee is.
        InviteResult invited = await invitations.InviteAsync(
            new InviteRequest
            {
                FirstName = candidate.FirstName,
                LastName = candidate.LastName,
                Email = candidate.Email,
                JobTitle = vacancy.PositionTitle,
                DepartmentId = departmentId,
                EmploymentType = vacancy.EmploymentType,
                StartDate = startDate,
                ManagerId = vacancy.HiringManagerId,

                // Everything recruitment already knew, so none of it is asked
                // for twice. All optional: a candidate with none of these
                // onboards exactly as before.
                Phone = candidate.Phone,
                WorkLocation = vacancy.Location,
                StartingSalary = accepted?.Salary,
                Currency = accepted?.Currency,
                Documents = documents,
                WorkEmail = workEmail,
            },
            cancellationToken);

        if (!invited.Succeeded)
        {
            await transaction.RollbackAsync(cancellationToken);

            return CandidateResult.Failed(CandidateOutcome.CouldNotCreateEmployee);
        }

        candidate.CreatedEmployeeId = invited.Employee!.Id;
        candidate.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return CandidateResult.Ok((await DescribeAsync([candidate], cancellationToken))[0]);
    }

    // ── internals ───────────────────────────────────────────────────────────

    private Task<Candidate?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        dbContext.Candidates.FirstOrDefaultAsync(
            candidate => candidate.Id == id, cancellationToken);

    // Carry the candidate to the stage this action belongs to, as part of the
    // caller's own SaveChanges. Shared with InterviewService, which drives the
    // fourth of these moves.
    private Task<MoveRefusal> AdvanceAsync(
        Candidate candidate,
        CandidateStage to,
        CancellationToken cancellationToken,
        IReadOnlyCollection<Scorecard>? pendingScorecards = null,
        IReadOnlyCollection<CandidateOffer>? pendingOffers = null) =>
        StageAdvance.ToAsync(
            dbContext, candidate, to, cancellationToken, pendingScorecards, pendingOffers);

    private async Task<MoveRefusal> RefusalAsync(
        Candidate candidate,
        CandidateStage to,
        CancellationToken cancellationToken)
    {
        Vacancy? vacancy = await dbContext.Vacancies
            .AsNoTracking()
            .FirstOrDefaultAsync(
                found => found.Id == candidate.VacancyId, cancellationToken);

        if (vacancy is null)
        {
            return MoveRefusal.StageNotEnabled;
        }

        List<Scorecard> scorecards = await dbContext.Scorecards
            .AsNoTracking()
            .Where(scorecard => scorecard.CandidateId == candidate.Id)
            .ToListAsync(cancellationToken);

        List<CandidateOffer> offers = await dbContext.CandidateOffers
            .AsNoTracking()
            .Where(offer => offer.CandidateId == candidate.Id)
            .ToListAsync(cancellationToken);

        int hired = await dbContext.Candidates
            .AsNoTracking()
            .CountAsync(
                other => other.VacancyId == candidate.VacancyId
                    && other.Stage == CandidateStage.Hired,
                cancellationToken);

        return RecruitmentPipeline.Refusal(
            candidate,
            to,
            RecruitmentPipeline.StagesFor(vacancy.Stages),
            scorecards,
            offers,
            vacancy.Openings,
            hired);
    }

    private static CandidateOutcome? Validate(CandidateRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.FirstName)
            || string.IsNullOrWhiteSpace(request.LastName))
        {
            return CandidateOutcome.NameRequired;
        }

        if (string.IsNullOrWhiteSpace(request.Email))
        {
            return CandidateOutcome.EmailRequired;
        }

        // Null is fine — nobody has scored them yet — but a number outside the scale
        // is refused rather than clamped. Storing 5 for a mistyped 9 would skew the
        // rating distribution with nothing on the record to show why.
        if (request.Rating is int rating && (rating < 1 || rating > 5))
        {
            return CandidateOutcome.RatingOutOfRange;
        }

        // An applicant nobody can reply to is an application nobody can act on,
        // and a typo here is only discovered when the rejection bounces.
        return MailAddress.TryCreate(request.Email.Trim(), out _)
            ? null
            : CandidateOutcome.EmailInvalid;
    }

    private async Task<IReadOnlyList<CandidateDto>> DescribeAsync(
        IReadOnlyList<Candidate> candidates,
        CancellationToken cancellationToken)
    {
        if (candidates.Count == 0)
        {
            return [];
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        List<Guid> ids = [.. candidates.Select(candidate => candidate.Id)];

        List<Scorecard> scorecards = await dbContext.Scorecards
            .AsNoTracking()
            .Where(scorecard => ids.Contains(scorecard.CandidateId))
            .ToListAsync(cancellationToken);

        List<CandidateOffer> offers = await dbContext.CandidateOffers
            .AsNoTracking()
            .Where(offer => ids.Contains(offer.CandidateId))
            .ToListAsync(cancellationToken);

        List<Guid> vacancyIds =
        [
            .. candidates.Select(candidate => candidate.VacancyId).Distinct(),
        ];

        Dictionary<Guid, string> titles = await dbContext.Vacancies
            .AsNoTracking()
            .Where(vacancy => vacancyIds.Contains(vacancy.Id))
            .ToDictionaryAsync(
                vacancy => vacancy.Id,
                vacancy => vacancy.PositionTitle,
                cancellationToken);

        List<Guid> ownerIds =
        [
            .. candidates.Select(candidate => candidate.OwnerEmployeeId).OfType<Guid>().Distinct(),
        ];

        Dictionary<Guid, string> owners = ownerIds.Count == 0
            ? []
            : await dbContext.Employees
                .AsNoTracking()
                .Where(employee => ownerIds.Contains(employee.Id))
                .ToDictionaryAsync(
                    employee => employee.Id,
                    employee => employee.FirstName + " " + employee.LastName,
                    cancellationToken);

        // How many times each of these has applied, in one query rather than per card.
        //
        // Counted off the internal applications that point at the candidate, because that
        // is where a re-application is recorded: the card is reused and put back in the
        // running, and the earlier decision stays on the application that carried it.
        List<Guid> candidateIds = [.. candidates.Select(candidate => candidate.Id)];

        List<(Guid CandidateId, DateTimeOffset SubmittedAt)> submissions = candidateIds.Count == 0
            ? []
            : [.. (await dbContext.InternalApplications
                .AsNoTracking()
                .Where(application => application.CandidateId != null
                    && candidateIds.Contains(application.CandidateId!.Value))
                .Select(application => new
                {
                    CandidateId = application.CandidateId!.Value,
                    application.SubmittedAt,
                })
                .ToListAsync(cancellationToken))
                .Select(row => (row.CandidateId, row.SubmittedAt))];

        return
        [
            .. candidates.Select(candidate =>
            {
                List<Scorecard> theirs =
                [
                    .. scorecards.Where(scorecard => scorecard.CandidateId == candidate.Id),
                ];

                // None means an outside applicant, who applied once through the careers
                // link — not a candidate with no applications at all.
                List<DateTimeOffset> applied =
                [
                    .. submissions
                        .Where(row => row.CandidateId == candidate.Id)
                        .Select(row => row.SubmittedAt),
                ];

                return new CandidateDto
                {
                    Id = candidate.Id,
                    VacancyId = candidate.VacancyId,
                    VacancyTitle = titles.GetValueOrDefault(candidate.VacancyId),
                    Name = candidate.FullName,
                    Email = candidate.Email,
                    Phone = candidate.Phone,
                    Source = candidate.Source,
                    Rating = candidate.Rating,
                    Stage = candidate.Stage,
                    Status = candidate.Status,
                    Skills = [.. candidate.Skills],
                    ExperienceSummary = candidate.ExperienceSummary,
                    Notes = candidate.Notes,
                    LinkedIn = candidate.LinkedIn,
                    CvFileId = candidate.CvFileId,
                    CoverLetterFileId = candidate.CoverLetterFileId,
                    Answers = [.. candidate.Answers],
                    GateProgress = candidate.GateProgress,
                    ApplicationCount = applied.Count == 0 ? 1 : applied.Count,
                    LatestApplicationAt = applied.Count == 0
                        ? candidate.AppliedAt
                        : applied.Max(),
                    OwnerEmployeeId = candidate.OwnerEmployeeId,
                    OwnerName = candidate.OwnerEmployeeId is Guid owner
                        ? owners.GetValueOrDefault(owner)
                        : null,
                    CreatedEmployeeId = candidate.CreatedEmployeeId,
                    RejectionReason = candidate.RejectionReason,
                    RejectedAt = candidate.RejectedAt,
                    AppliedAt = candidate.AppliedAt,
                    UpdatedAt = candidate.UpdatedAt,
                    DaysInStage = Candidates.DaysInStage(candidate, now),
                    Scorecards =
                    [
                        .. theirs
                            .OrderBy(scorecard => scorecard.CreatedAt)
                            .Select(scorecard => new ScorecardDto
                            {
                                Id = scorecard.Id,
                                InterviewId = scorecard.InterviewId,
                                ByEmployeeId = scorecard.ByEmployeeId,
                                ByName = scorecard.ByName,
                                Criteria = [.. scorecard.Criteria],
                                Overall = Scorecards.Overall(scorecard.Criteria),
                                Recommendation = scorecard.Recommendation,
                                Comment = scorecard.Comment,
                                CreatedAt = scorecard.CreatedAt,
                            }),
                    ],

                    // Null when nobody has met them, which is not zero.
                    Score = Scorecards.AverageFor(theirs),

                    Offers =
                    [
                        .. offers
                            .Where(offer => offer.CandidateId == candidate.Id)
                            .OrderBy(offer => offer.SentAt)
                            .Select(offer => new OfferDto
                            {
                                Id = offer.Id,
                                Status = offer.Status,
                                Salary = offer.Salary,
                                Currency = offer.Currency,
                                StartDate = offer.StartDate,
                                Notes = offer.Notes,
                                AttachmentFileId = offer.AttachmentFileId,
                                SentAt = offer.SentAt,
                                RespondedAt = offer.RespondedAt,
                                ResponseNote = offer.ResponseNote,
                            }),
                    ],
                };
            }),
        ];
    }

    private Guid? UserId() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    // Users are not tenant-scoped, so this needs its own tenant clause.
    private async Task<Guid?> AuthorAsync(CancellationToken cancellationToken)
    {
        if (UserId() is not Guid userId || currentTenant.TenantId is not Guid tenantId)
        {
            return null;
        }

        // Who the caller is *at this company*, which is the membership's answer now:
        // the same account has a different employee record at each.
        return await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.UserId == userId
                && membership.TenantId == tenantId)
            .Select(membership => membership.EmployeeId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<string?> AuthorNameAsync(CancellationToken cancellationToken)
    {
        if (UserId() is not Guid userId || currentTenant.TenantId is not Guid tenantId)
        {
            return null;
        }

        // Only if they belong here. A name is harmless, but answering for a caller with
        // no membership at this company would be answering about somebody else's staff.
        return await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.UserId == userId
                && membership.TenantId == tenantId)
            .Join(
                dbContext.Users.AsNoTracking(),
                membership => membership.UserId,
                user => user.Id,
                (_, user) => (user.FirstName + " " + user.LastName).Trim())
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken) =>
        TenantClock.DayOf(timeProvider.GetUtcNow(), await ZoneAsync(cancellationToken));

    private async Task<string?> ZoneAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return null;
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return settings?.TimeZoneId;
    }
}
