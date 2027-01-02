using Microsoft.EntityFrameworkCore;
using Motee.Application.Approvals;
using Motee.Application.Common;
using Motee.Application.Recruitment;
using Motee.Application.Tenancy;
using Motee.Application.Workflows;
using Motee.Domain.Approvals;
using Motee.Domain.Organisation;
using Motee.Domain.Recruitment;
using Motee.Domain.Tenants;
using Motee.Domain.Workflows;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Recruitment;

// Vacancies.
//
// The status is read, not just stored. Every description recomputes the
// pipeline-driven half from the candidates, so the badge on the vacancy and the
// board beneath it cannot disagree — the alternative is a field somebody has to
// remember to set, which in practice means every vacancy sits on "open" forever
// and filling the last opening never closes the role.
internal sealed class VacancyService(
    MoteeDbContext dbContext,
    ICurrentTenant currentTenant,
    IRequestContext requestContext,
    IApprovalService approvals,
    IApprovalTemplateService approvalTemplates,
    IWorkflowTrigger workflows,
    TimeProvider timeProvider) : IVacancyService
{
    // The hiring work a signed-off role implies: agree the job description, write the
    // advert, line up the interviewers.
    //
    // Fired wherever a vacancy reaches Approved, which is three places — converted from
    // an authorised workforce request, submitted at a company with no vacancy chain, and
    // the chain itself completing. All three are the same event to a recruiter, and a
    // hook on only one of them would mean the tasks appeared or did not depending on how
    // the company had configured its approvals.
    //
    // Today rather than the target start date: this is work that begins now, unlike
    // preboarding, whose offsets are counted from day one.
    private async Task StartHiringWorkAsync(Vacancy vacancy, CancellationToken cancellationToken) =>
        await workflows.FireAsync(
            new FireWorkflowRequest
            {
                On = WorkflowTriggerEvent.RecruitmentInitiated,
                SubjectKind = RunSubjectKind.Vacancy,
                SubjectId = vacancy.Id,
                SubjectName = vacancy.PositionTitle,
                DepartmentId = vacancy.DepartmentId,
                EmploymentType = vacancy.EmploymentType,
                Context = WorkflowFacts.For(vacancy.EmploymentType),
            },
            cancellationToken);

    public async Task<PagedResult<VacancyDto>> ListAsync(
        VacancyQuery query,
        CancellationToken cancellationToken = default)
    {
        IQueryable<Vacancy> source = dbContext.Vacancies.AsNoTracking();

        if (query.Status is VacancyStatus status)
        {
            source = source.Where(vacancy => vacancy.Status == status);
        }

        if (query.DepartmentId is Guid departmentId)
        {
            source = source.Where(vacancy => vacancy.DepartmentId == departmentId);
        }

        if (query.HiringManagerId is Guid managerId)
        {
            source = source.Where(vacancy => vacancy.HiringManagerId == managerId);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            string term = query.Search.Trim();

            source = source.Where(vacancy =>
                EF.Functions.ILike(vacancy.PositionTitle, $"%{term}%")
                    || (vacancy.Reference != null
                        && EF.Functions.ILike(vacancy.Reference, $"%{term}%")));
        }

        int total = await source.CountAsync(cancellationToken);

        List<Vacancy> page = await source
            .OrderByDescending(vacancy => vacancy.CreatedAt)
            .Skip(query.Skip)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        IReadOnlyList<VacancyDto> described = await DescribeAsync(page, cancellationToken);

        // Applied after describing, because "still recruiting" depends on the
        // derived status and on today's date — neither of which the query
        // translator can see. The total is left alone rather than pretending it
        // narrowed: the alternative is loading every row to count them.
        if (query.RecruitingOnly)
        {
            described = [.. described.Where(vacancy => vacancy.IsAcceptingApplications)];
        }

        return new PagedResult<VacancyDto>
        {
            Items = described,
            Page = query.Page,
            PageSize = query.PageSize,
            TotalItems = total,
        };
    }

    public async Task<VacancyDto?> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        Vacancy? vacancy = await dbContext.Vacancies
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        return vacancy is null
            ? null
            : (await DescribeAsync([vacancy], cancellationToken))[0];
    }

    public async Task<VacancyResult> CreateAsync(
        VacancyRequest request,
        CancellationToken cancellationToken = default)
    {
        if (Validate(request) is VacancyOutcome problem)
        {
            return VacancyResult.Failed(problem);
        }

        if (await PostingProblemAsync(request, null, cancellationToken) is VacancyResult refused)
        {
            return refused;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        Vacancy vacancy = new()
        {
            Id = Guid.NewGuid(),
            PositionTitle = request.PositionTitle.Trim(),
            DepartmentId = request.DepartmentId,
            HiringManagerId = request.HiringManagerId,
            ReportingManagerId = request.ReportingManagerId,
            RecruiterId = request.RecruiterId,
            HrBusinessPartnerId = request.HrBusinessPartnerId,
            InterviewPanel = [.. request.InterviewPanel ?? []],
            EmploymentType = request.EmploymentType,
            HiringPriority = request.HiringPriority,
            Location = request.Location?.Trim(),
            Openings = request.Openings,
            SalaryMin = request.SalaryMin,
            SalaryMax = request.SalaryMax,
            SalaryBandName = Trimmed(request.SalaryBandName),
            Currency = request.Currency?.Trim().ToUpperInvariant(),
            JobDescription = request.JobDescription?.Trim(),
            JobDescriptionSource = request.JobDescriptionSource,
            JobDescriptionTemplateId = request.JobDescriptionTemplateId,
            JobDescriptionFileId = request.JobDescriptionFileId,
            DurationMonths = request.DurationMonths,
            Qualifications = request.Qualifications?.Trim(),
            RequiredSkills = [.. request.RequiredSkills ?? []],
            TargetStartDate = request.TargetStartDate,
            ExpiryDate = request.ExpiryDate,
            OpenToInternalApplicants = request.OpenToInternalApplicants ?? false,

            // What the workforce request authorised, when there was one. Set
            // here rather than by the conversion writing to the row afterwards,
            // so a converted vacancy is a vacancy from the moment it exists.
            WorkforceRequestId = request.WorkforceRequestId,
            BudgetEstimate = request.BudgetEstimate,
            Grade = Trimmed(request.Grade),
            CostCentreCode = Trimmed(request.CostCentreCode),
            BusinessUnitId = request.BusinessUnitId,
            HiringReason = request.HiringReason,
            InternalNote = request.InternalNote?.Trim(),

            // Entry and exit put back if the caller left them out, so a role
            // cannot be configured with no way in or out of its own pipeline.
            Stages = [.. RecruitmentPipeline.StagesFor(
                request.Stages ?? RecruitmentPipeline.Order)],
            Advert = request.Advert,
            ApplicationForm = [.. request.ApplicationForm ?? []],
            PostingPlatforms = [.. request.PostingPlatforms ?? []],
            FilterConstraints = [.. request.FilterConstraints ?? []],
            AutoCloseOnExpiry = request.AutoCloseOnExpiry ?? false,
            ScheduledPublishAt =
                request.ClearScheduledPublish ? null : request.ScheduledPublishAt,

            // Draft, always. Writing a vacancy and publishing it are separate
            // acts, and creating straight into "open" would mean no way to save
            // a half-written one.
            Status = VacancyStatus.Draft,
            CreatedByUserId = UserId(),
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.Vacancies.Add(vacancy);
        await dbContext.SaveChangesAsync(cancellationToken);

        return VacancyResult.Ok((await DescribeAsync([vacancy], cancellationToken))[0]);
    }

    public async Task<VacancyResult> UpdateAsync(
        Guid id,
        VacancyRequest request,
        CancellationToken cancellationToken = default)
    {
        Vacancy? vacancy = await FindAsync(id, cancellationToken);

        if (vacancy is null)
        {
            return VacancyResult.Failed(VacancyOutcome.NotFound);
        }

        if (Validate(request) is VacancyOutcome problem)
        {
            return VacancyResult.Failed(problem);
        }

        if (await PostingProblemAsync(request, vacancy, cancellationToken)
            is VacancyResult refused)
        {
            return refused;
        }

        vacancy.PositionTitle = request.PositionTitle.Trim();
        vacancy.DepartmentId = request.DepartmentId;
        vacancy.HiringManagerId = request.HiringManagerId;
        vacancy.ReportingManagerId = request.ReportingManagerId;
        vacancy.RecruiterId = request.RecruiterId;
        vacancy.HrBusinessPartnerId = request.HrBusinessPartnerId;
        vacancy.InterviewPanel = [.. request.InterviewPanel ?? []];
        vacancy.EmploymentType = request.EmploymentType;
        vacancy.HiringPriority = request.HiringPriority;
        vacancy.Location = request.Location?.Trim();
        vacancy.Openings = request.Openings;
        vacancy.SalaryMin = request.SalaryMin;
        vacancy.SalaryMax = request.SalaryMax;
        vacancy.SalaryBandName = Trimmed(request.SalaryBandName);
        vacancy.Currency = request.Currency?.Trim().ToUpperInvariant();
        vacancy.JobDescription = request.JobDescription?.Trim();
        vacancy.JobDescriptionSource = request.JobDescriptionSource;
        vacancy.JobDescriptionTemplateId = request.JobDescriptionTemplateId;
        vacancy.JobDescriptionFileId = request.JobDescriptionFileId;
        vacancy.DurationMonths = request.DurationMonths;
        vacancy.Qualifications = request.Qualifications?.Trim();
        vacancy.RequiredSkills = [.. request.RequiredSkills ?? []];
        vacancy.TargetStartDate = request.TargetStartDate;
        vacancy.ExpiryDate = request.ExpiryDate;

        // Left alone when the request does not mention it, unlike the fields above.
        // Those are the role's description and an edit that omits one means to clear
        // it; this one decides whether staff can see the role at all, and clearing it
        // by omission would take a role off the board as a side effect of a title fix.
        if (request.OpenToInternalApplicants is bool internalOpen)
        {
            vacancy.OpenToInternalApplicants = internalOpen;
        }

        vacancy.Stages = [.. RecruitmentPipeline.StagesFor(
            request.Stages ?? vacancy.Stages)];

        // Left alone when the request does not carry them. The advert editor and the form
        // builder are separate screens from the vacancy form, and a save from one must
        // not blank the other's work — an empty list is how HR clears the questions, which
        // is a different thing from not mentioning them.
        if (request.Advert is JobAdvert advert)
        {
            vacancy.Advert = advert;
        }

        if (request.ApplicationForm is IReadOnlyList<ApplicationFormField> form)
        {
            vacancy.ApplicationForm = [.. form];
        }

        if (request.PostingPlatforms is IReadOnlyList<string> boards)
        {
            vacancy.PostingPlatforms = [.. boards];
        }

        if (request.FilterConstraints is IReadOnlyList<VacancyFilterConstraint> filters)
        {
            vacancy.FilterConstraints = [.. filters];
        }

        if (request.AutoCloseOnExpiry is bool autoClose)
        {
            vacancy.AutoCloseOnExpiry = autoClose;
        }

        // Two instructions, not one: "there is no date" and "do not touch the date" are
        // different, and a single nullable field cannot say both. Clearing also clears
        // the last failure, because a schedule that no longer exists cannot still be
        // failing.
        if (request.ClearScheduledPublish)
        {
            vacancy.ScheduledPublishAt = null;
            vacancy.ScheduledPublishFailure = null;
        }
        else if (request.ScheduledPublishAt is DateOnly publishOn)
        {
            // A new date is a fresh attempt. Whatever stopped the last one may be exactly
            // what HR has just fixed, and leaving the old reason showing would say
            // otherwise.
            if (vacancy.ScheduledPublishAt != publishOn)
            {
                vacancy.ScheduledPublishFailure = null;
            }

            vacancy.ScheduledPublishAt = publishOn;
        }

        // What the chain signed off is the authorisation record, so an edit
        // cannot move it. A vacancy nobody authorised has no such record to
        // protect, and its own figures stay editable.
        //
        // The edit screen posts the advert and the fields it shows, which are
        // none of these — so writing them from the request would blank the
        // budget, the cost centre and the case for hiring on the first save
        // after conversion, and that save happens immediately.
        if (vacancy.WorkforceRequestId is null)
        {
            vacancy.BudgetEstimate = request.BudgetEstimate;
            vacancy.CostCentreCode = Trimmed(request.CostCentreCode);
            vacancy.BusinessUnitId = request.BusinessUnitId;
            vacancy.HiringReason = request.HiringReason;
            vacancy.Grade = Trimmed(request.Grade);
            vacancy.InternalNote = Trimmed(request.InternalNote);
        }

        vacancy.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return VacancyResult.Ok((await DescribeAsync([vacancy], cancellationToken))[0]);
    }

    public async Task<IReadOnlyList<PublishWarningDto>> WarningsAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        Vacancy? vacancy = await dbContext.Vacancies
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        return vacancy is null ? [] : Warnings(vacancy, await TodayAsync(cancellationToken));
    }

    public async Task<VacancyResult> SubmitAsync(
        Guid id,
        Guid? signatureFileId = null,
        CancellationToken cancellationToken = default)
    {
        Vacancy? vacancy = await FindAsync(id, cancellationToken);

        if (vacancy is null)
        {
            return VacancyResult.Failed(VacancyOutcome.NotFound);
        }

        if (vacancy.Status != VacancyStatus.Draft)
        {
            return VacancyResult.Failed(VacancyOutcome.NotInThatState);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        // A vacancy converted from a workforce request is already authorised.
        // The request went through the chain and somebody approved the
        // headcount, the budget and the cost centre; sending the vacancy round
        // the same approvers for the same post is asking them to agree twice to
        // one decision — and the second ask is the one that sits unanswered
        // while the role goes unadvertised.
        //
        // Only companies that have configured a vacancy chain ever saw this,
        // because the seeder sets up the workforce-request chain and not a
        // vacancy one. That made it a trap for exactly the companies who had
        // taken the most care over their approvals.
        if (vacancy.WorkforceRequestId is not null)
        {
            vacancy.Status = VacancyStatus.Approved;
            vacancy.UpdatedAt = now;

            await dbContext.SaveChangesAsync(cancellationToken);
            await StartHiringWorkAsync(vacancy, cancellationToken);

            return VacancyResult.Ok((await DescribeAsync([vacancy], cancellationToken))[0]);
        }

        ApprovalResult chain = await approvals.StartAsync(
            new StartApprovalRequest
            {
                DocumentType = ApprovalDocumentTypes.JobRequisition,
                SubjectType = VacancySubject.Type,
                SubjectId = vacancy.Id,
                SubjectEmployeeId = vacancy.HiringManagerId,

                // What the submissions register shows instead of a bare document
                // type: the role being asked for, and the shape of the ask.
                Title = vacancy.PositionTitle,
                Summary = Summarise(vacancy),
                SignatureFileId = signatureFileId,
            },
            cancellationToken);

        if (chain.Succeeded)
        {
            vacancy.ApprovalInstanceId = chain.Approval!.Id;
            vacancy.Status = VacancyStatus.PendingApproval;
        }
        else if (chain.Outcome == ApprovalOutcome.TemplateNotFound)
        {
            // No chain configured for job vacancies. Approved outright rather
            // than left pending for ever: a company that has not set one up is
            // not a company where hiring should be impossible, and the
            // alternative is a queue nobody owns filling up silently.
            vacancy.Status = VacancyStatus.Approved;
        }
        else
        {
            // The chain exists but could not run — nobody to ask, which happens
            // when a step resolves to somebody with no account, or a declaration the
            // sender was asked for and did not give. The draft is left exactly as it
            // was rather than half-submitted, and the reason says which, because one
            // of those two the sender can fix and the other they cannot.
            return VacancyResult.Failed(
                ApprovalStartFailures.NeedsSignature(chain.Outcome)
                    ? VacancyOutcome.SignatureRequired
                    : VacancyOutcome.CouldNotStartApproval,
                chain.Reason);
        }

        vacancy.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        // Approved outright, because the company has no vacancy chain. The hiring work
        // starts here for them; for everybody else it starts when their chain settles,
        // which the approval observer picks up.
        if (vacancy.Status == VacancyStatus.Approved)
        {
            await StartHiringWorkAsync(vacancy, cancellationToken);
        }

        return VacancyResult.Ok((await DescribeAsync([vacancy], cancellationToken))[0]);
    }

    public async Task<VacancyResult> PublishAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        Vacancy? vacancy = await FindAsync(id, cancellationToken);

        if (vacancy is null)
        {
            return VacancyResult.Failed(VacancyOutcome.NotFound);
        }

        if (vacancy.Status is not (VacancyStatus.Draft or VacancyStatus.Approved))
        {
            return VacancyResult.Failed(VacancyOutcome.NotInThatState);
        }

        // A draft may go straight out only where the company asks for no sign-off.
        // Without this the gate is skippable by never submitting, which would make
        // the whole stage advisory — and with no chain configured this is every
        // vacancy ever published on the product, so it has to stay allowed there.
        //
        // A converted vacancy is exempt for the same reason it skips the chain
        // on submit: the workforce request behind it was approved, and that is
        // the sign-off. Without this, publishing it straight from draft would be
        // refused as unapproved at a company whose approvals are configured.
        if (vacancy.Status == VacancyStatus.Draft
            && vacancy.WorkforceRequestId is null
            && await ChainExistsAsync(cancellationToken))
        {
            return VacancyResult.Failed(VacancyOutcome.NotApproved);
        }

        DateOnly today = await TodayAsync(cancellationToken);

        // The blocking warnings, as refusals. The advisory ones are left for
        // the screen to show — a vacancy with no salary band attracts the wrong
        // applicants, which is a judgement call rather than a fault.
        if (string.IsNullOrWhiteSpace(vacancy.JobDescription))
        {
            return VacancyResult.Failed(VacancyOutcome.JobDescriptionRequired);
        }

        if (vacancy.HiringManagerId is null)
        {
            return VacancyResult.Failed(VacancyOutcome.HiringManagerRequired);
        }

        if (Vacancies.HasExpired(vacancy, today))
        {
            return VacancyResult.Failed(VacancyOutcome.ExpiryBeforeToday);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        // Issued once. A vacancy held and resumed keeps the number agencies
        // have already been given.
        vacancy.Reference ??= await NextReferenceAsync(today.Year, cancellationToken);

        // And the link people apply through, minted here for the same reason and on the
        // same terms. Only the reset route used to mint one, so a published vacancy had
        // nowhere to send applicants until somebody pressed Reset on a link that did not
        // exist — and the screen hides that button until there is one. Published with no
        // way to apply is the one state a live vacancy must not be in.
        vacancy.PublicToken ??= PublicVacancyService.NewToken();

        vacancy.Status = VacancyStatus.Open;
        vacancy.PublishedAt ??= now;

        // Whatever stopped a scheduled attempt has plainly been dealt with, since the
        // same checks have just passed. The date itself is kept, so the record still says
        // the role went out on the day somebody chose.
        vacancy.ScheduledPublishFailure = null;
        vacancy.UpdatedAt = now;

        await dbContext.SaveChangesAsync(cancellationToken);

        return VacancyResult.Ok((await DescribeAsync([vacancy], cancellationToken))[0]);
    }

    public Task<VacancyResult> HoldAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        TransitionAsync(
            id,
            VacancyStatus.OnHold,
            status => Vacancies.IsRecruiting(status),
            cancellationToken);

    public async Task<VacancyResult> ResumeAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        // Resume lands on Open, which is where Publish lands, so it answers the same
        // question about the closing date. Without this, taking a role off hold after
        // its date had passed produced a vacancy reading Open and accepting nothing —
        // the one state that makes the status look like it is lying. Move the date
        // first, then resume.
        if (await FindAsync(id, cancellationToken) is Vacancy vacancy
            && Vacancies.HasExpired(vacancy, await TodayAsync(cancellationToken)))
        {
            return VacancyResult.Failed(VacancyOutcome.ExpiryBeforeToday);
        }

        return await TransitionAsync(
            id,
            VacancyStatus.Open,
            status => status == VacancyStatus.OnHold,
            cancellationToken);
    }

    public Task<VacancyResult> CloseAsync(
        Guid id,
        string? reason = null,
        CancellationToken cancellationToken = default) =>
        TransitionAsync(
            id,
            VacancyStatus.Closed,
            status => status is not (VacancyStatus.Closed or VacancyStatus.Cancelled),
            cancellationToken);

    public Task<VacancyResult> CancelAsync(
        Guid id,
        string? reason = null,
        CancellationToken cancellationToken = default) =>
        TransitionAsync(
            id,
            VacancyStatus.Cancelled,
            status => status is not (VacancyStatus.Closed or VacancyStatus.Cancelled),
            cancellationToken);

    public async Task<VacancyOutcome> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        Vacancy? vacancy = await FindAsync(id, cancellationToken);

        if (vacancy is null)
        {
            return VacancyOutcome.NotFound;
        }

        // Closing keeps the funnel; deleting would take the applicants, their
        // scorecards and their offers with it. Somebody who applied is a record
        // of what happened, not a draft.
        if (await dbContext.Candidates.AnyAsync(
                candidate => candidate.VacancyId == id, cancellationToken))
        {
            return VacancyOutcome.HasCandidates;
        }

        dbContext.Vacancies.Remove(vacancy);
        await dbContext.SaveChangesAsync(cancellationToken);

        return VacancyOutcome.Succeeded;
    }

    public async Task<VacancyResult> ResetPublicLinkAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        Vacancy? vacancy = await FindAsync(id, cancellationToken);

        if (vacancy is null)
        {
            return VacancyResult.Failed(VacancyOutcome.NotFound);
        }

        // Minting and replacing are the same act, because there is no state in which a
        // company wants a second link beside the first. Whatever was shared stops working
        // the moment this is saved, which is what a reset is for.
        vacancy.PublicToken = PublicVacancyService.NewToken();
        vacancy.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return VacancyResult.Ok((await DescribeAsync([vacancy], cancellationToken))[0]);
    }

    // ── internals ───────────────────────────────────────────────────────────

    private async Task<VacancyResult> TransitionAsync(
        Guid id,
        VacancyStatus to,
        Func<VacancyStatus, bool> allowedFrom,
        CancellationToken cancellationToken)
    {
        Vacancy? vacancy = await FindAsync(id, cancellationToken);

        if (vacancy is null)
        {
            return VacancyResult.Failed(VacancyOutcome.NotFound);
        }

        // Tested against the derived status, not the stored one. A vacancy
        // sitting on Open in the column but interviewing in practice is still a
        // live vacancy, and holding it must not be refused because the column
        // has not caught up.
        VacancyStatus current = await DeriveAsync(vacancy, cancellationToken);

        if (!allowedFrom(current))
        {
            return VacancyResult.Failed(VacancyOutcome.NotInThatState);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        vacancy.Status = to;
        vacancy.UpdatedAt = now;

        if (to is VacancyStatus.Closed or VacancyStatus.Cancelled)
        {
            vacancy.ClosedAt = now;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        return VacancyResult.Ok((await DescribeAsync([vacancy], cancellationToken))[0]);
    }

    private Task<Vacancy?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        dbContext.Vacancies.FirstOrDefaultAsync(
            vacancy => vacancy.Id == id, cancellationToken);

    private async Task<VacancyStatus> DeriveAsync(
        Vacancy vacancy,
        CancellationToken cancellationToken)
    {
        List<Candidate> candidates = await dbContext.Candidates
            .AsNoTracking()
            .Where(candidate => candidate.VacancyId == vacancy.Id)
            .ToListAsync(cancellationToken);

        return Vacancies.Derive(vacancy.Status, vacancy.Openings, candidates);
    }

    private static VacancyOutcome? Validate(VacancyRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.PositionTitle))
        {
            return VacancyOutcome.TitleRequired;
        }

        if (request.Openings < 1)
        {
            return VacancyOutcome.OpeningsNotPositive;
        }

        // A band whose floor is above its ceiling is a typo that would be
        // published to a job board.
        if (request.SalaryMin is decimal min
            && request.SalaryMax is decimal max
            && min > max)
        {
            return VacancyOutcome.SalaryRangeInverted;
        }

        if (request.DurationMonths is int months)
        {
            if (months < 1)
            {
                return VacancyOutcome.DurationNotPositive;
            }

            if (!EmploymentTypes.Ends(request.EmploymentType))
            {
                return VacancyOutcome.DurationNotFixedTerm;
            }
        }

        // The source and the thing it points at have to agree, in both
        // directions: a template with no template cannot say which one, and a
        // description typed by hand that carries a file disagrees with itself
        // about where the words came from.
        bool sourceAgrees = request.JobDescriptionSource switch
        {
            JobDescriptionSource.Template =>
                request.JobDescriptionTemplateId is not null
                && request.JobDescriptionFileId is null,
            JobDescriptionSource.Upload =>
                request.JobDescriptionFileId is not null
                && request.JobDescriptionTemplateId is null,
            _ => request.JobDescriptionTemplateId is null
                && request.JobDescriptionFileId is null,
        };

        if (!sourceAgrees)
        {
            return VacancyOutcome.JobDescriptionSourceMismatch;
        }

        return null;
    }

    // The posting sites, the saved filters, and the two scheduling dates.
    //
    // Separate from Validate because it needs the company's own today and the row being
    // edited, and because only this part is checked against what the request is actually
    // changing rather than against the request as a whole.
    //
    // Null means nothing is wrong.
    private async Task<VacancyResult?> PostingProblemAsync(
        VacancyRequest request,
        Vacancy? existing,
        CancellationToken cancellationToken)
    {
        if (request.PostingPlatforms is IReadOnlyList<string> boards
            && VacancyPostings.CheckSites(boards) is VacancyPostingRefusal tooMany
            && tooMany != VacancyPostingRefusal.None)
        {
            return VacancyResult.Refused(tooMany);
        }

        // Only the filters this request is actually setting.
        //
        // The builder posts the whole vacancy on every save, including from screens that
        // have nothing to do with filters. Re-checking a list the caller did not touch
        // would mean one stale filter blocks an unrelated edit — somebody fixing a salary
        // band refused because of a filter on a question deleted last week. So an
        // unchanged list is carried through, and a filter being added or edited is
        // checked.
        //
        // What that leaves — a question deleted while a filter on it survives — is
        // reported by Warnings instead, as advisory, which is already where this product
        // says what ought to be sorted out before a role goes live.
        if (request.FilterConstraints is IReadOnlyList<VacancyFilterConstraint> filters
            && !SameFilters(filters, existing?.FilterConstraints))
        {
            IReadOnlyList<ApplicationFormField> form =
                request.ApplicationForm ?? existing?.ApplicationForm ?? [];

            VacancyPostingRefusal refusal = VacancyPostings.CheckFilters(
                filters, form, out string? offending);

            if (refusal != VacancyPostingRefusal.None)
            {
                return VacancyResult.Refused(refusal, offending);
            }
        }

        // The same reasoning for the publish date. A date already stored and already past
        // — because the role was published on it — must not refuse every later edit, so
        // only a date the caller is setting is measured against today.
        DateOnly? wanted = request.ClearScheduledPublish ? null : request.ScheduledPublishAt;

        if (wanted is DateOnly publishOn && publishOn != existing?.ScheduledPublishAt)
        {
            VacancyPostingRefusal refusal = VacancyPostings.CheckSchedule(
                publishOn, request.ExpiryDate, await TodayAsync(cancellationToken));

            if (refusal != VacancyPostingRefusal.None)
            {
                return VacancyResult.Refused(refusal);
            }
        }

        return null;
    }

    // Compared by value, so a save that merely echoes the filters back is not treated as
    // a change. Records compare structurally, and the lists inside them do not — hence
    // the explicit walk rather than SequenceEqual on the outer list alone.
    private static bool SameFilters(
        IReadOnlyList<VacancyFilterConstraint> incoming,
        IReadOnlyList<VacancyFilterConstraint>? stored)
    {
        if (stored is null || incoming.Count != stored.Count)
        {
            return false;
        }

        for (int index = 0; index < incoming.Count; index++)
        {
            VacancyFilterConstraint left = incoming[index];
            VacancyFilterConstraint right = stored[index];

            if (!string.Equals(left.Id, right.Id, StringComparison.Ordinal)
                || !string.Equals(left.Name, right.Name, StringComparison.Ordinal)
                || left.Match != right.Match
                || !left.Conditions.SequenceEqual(right.Conditions))
            {
                return false;
            }
        }

        return true;
    }

    // What ought to be sorted out before this goes live.
    //
    // Blocking where the vacancy would waste an applicant's time — nothing to
    // read, nobody answerable. Advisory where it merely attracts the wrong
    // people. Returned as a list rather than one at a time, so the screen shows
    // the whole job instead of revealing it a refusal at a time.
    private static IReadOnlyList<PublishWarningDto> Warnings(
        Vacancy vacancy,
        DateOnly today)
    {
        List<PublishWarningDto> warnings = [];

        if (string.IsNullOrWhiteSpace(vacancy.JobDescription))
        {
            warnings.Add(new PublishWarningDto
            {
                Field = "Job description",
                Message = "Applicants have nothing to read without one.",
                IsBlocking = true,
            });
        }

        if (vacancy.HiringManagerId is null)
        {
            warnings.Add(new PublishWarningDto
            {
                Field = "Hiring manager",
                Message = "Nobody is assigned to own this hire.",
                IsBlocking = true,
            });
        }

        if (Vacancies.HasExpired(vacancy, today))
        {
            warnings.Add(new PublishWarningDto
            {
                Field = "Closing date",
                Message = "The closing date has already passed.",
                IsBlocking = true,
            });
        }

        if (vacancy.SalaryMin is null && vacancy.SalaryMax is null)
        {
            warnings.Add(new PublishWarningDto
            {
                Field = "Salary",
                Message = "No salary range set — expect more unsuitable applicants.",
                IsBlocking = false,
            });
        }

        if (vacancy.RequiredSkills.Count == 0)
        {
            warnings.Add(new PublishWarningDto
            {
                Field = "Required skills",
                Message = "Nothing listed, so applicants cannot tell whether to apply.",
                IsBlocking = false,
            });
        }

        if (vacancy.RecruiterId is null)
        {
            warnings.Add(new PublishWarningDto
            {
                Field = "Recruiter",
                Message = "Applicants will have no owner until one is named.",
                IsBlocking = false,
            });
        }

        // A saved filter left pointing at a question the form no longer asks.
        //
        // Advisory rather than blocking, and reported here rather than refused on save.
        // A filter is only meaningful against the form it was built on, so deleting a
        // question leaves a filter that matches nobody and looks right doing it — but
        // refusing the save would let one stale filter block an unrelated edit, and
        // quietly dropping it would lose work HR might want back. Saying so is the only
        // answer that does neither.
        //
        // Named one filter at a time, because "some of your filters are stale" on a
        // screen holding eight of them is not a message anybody can act on.
        foreach (VacancyFilterConstraint filter in vacancy.FilterConstraints)
        {
            bool orphaned = filter.Conditions.Any(condition =>
                !vacancy.ApplicationForm.Any(field => string.Equals(
                    field.Id, condition.FieldId, StringComparison.Ordinal)));

            if (orphaned)
            {
                warnings.Add(new PublishWarningDto
                {
                    Field = $"Filter: {filter.Name}",
                    Message =
                        "This filter asks about a question the form no longer has, so it "
                        + "will match nobody. Remove it or put the question back.",
                    IsBlocking = false,
                });
            }
        }

        return warnings;
    }

    // Per year, continuing from the highest already issued. Read rather than
    // counted, so holding and resuming never hands out a reference twice.
    private async Task<string> NextReferenceAsync(int year, CancellationToken cancellationToken)
    {
        string prefix = $"{VacancyReferences.Prefix}-{year}-";

        List<string> issued = await dbContext.Vacancies
            .AsNoTracking()
            .Where(vacancy => vacancy.Reference != null
                && vacancy.Reference.StartsWith(prefix))
            .Select(vacancy => vacancy.Reference!)
            .ToListAsync(cancellationToken);

        int highest = issued.Aggregate(
            0,
            (max, reference) =>
                VacancyReferences.TrySequenceOf(reference, year, out int sequence)
                    && sequence > max
                    ? sequence
                    : max);

        return VacancyReferences.Format(year, highest + 1);
    }

    private async Task<IReadOnlyList<VacancyDto>> DescribeAsync(
        IReadOnlyList<Vacancy> vacancies,
        CancellationToken cancellationToken)
    {
        if (vacancies.Count == 0)
        {
            return [];
        }

        DateOnly today = await TodayAsync(cancellationToken);

        // One reading of the clock for the whole page, so two roles on the same list
        // cannot report their age against different moments.
        DateTimeOffset now = timeProvider.GetUtcNow();

        List<Guid> ids = [.. vacancies.Select(vacancy => vacancy.Id)];

        List<Candidate> candidates = await dbContext.Candidates
            .AsNoTracking()
            .Where(candidate => ids.Contains(candidate.VacancyId))
            .ToListAsync(cancellationToken);

        List<Guid> candidateIds = [.. candidates.Select(candidate => candidate.Id)];

        List<CandidateOffer> offers = candidateIds.Count == 0
            ? []
            : await dbContext.CandidateOffers
                .AsNoTracking()
                .Where(offer => candidateIds.Contains(offer.CandidateId))
                .ToListAsync(cancellationToken);

        Dictionary<Guid, string> people = await PeopleAsync(vacancies, cancellationToken);

        Dictionary<Guid, string> departments = await dbContext.Departments
            .AsNoTracking()
            .ToDictionaryAsync(
                department => department.Id, department => department.Name, cancellationToken);

        return
        [
            .. vacancies.Select(vacancy =>
            {
                List<Candidate> mine =
                [
                    .. candidates.Where(
                        candidate => candidate.VacancyId == vacancy.Id),
                ];

                HashSet<Guid> mineIds = [.. mine.Select(candidate => candidate.Id)];

                List<CandidateOffer> theirOffers =
                [
                    .. offers.Where(offer => mineIds.Contains(offer.CandidateId)),
                ];

                VacancyStatus status = Vacancies.Derive(
                    vacancy.Status, vacancy.Openings, mine);

                int hired = mine.Count(
                    candidate => candidate.Stage == CandidateStage.Hired);

                IReadOnlyList<CandidateStage> stages =
                    RecruitmentPipeline.StagesFor(vacancy.Stages);

                return new VacancyDto
                {
                    Id = vacancy.Id,
                    Reference = vacancy.Reference,
                    PositionTitle = vacancy.PositionTitle,
                    DepartmentId = vacancy.DepartmentId,
                    Department = Named(departments, vacancy.DepartmentId),
                    HiringManagerId = vacancy.HiringManagerId,
                    HiringManager = Named(people, vacancy.HiringManagerId),
                    ReportingManagerId = vacancy.ReportingManagerId,
                    ReportingManager = Named(people, vacancy.ReportingManagerId),
                    RecruiterId = vacancy.RecruiterId,
                    Recruiter = Named(people, vacancy.RecruiterId),
                    HrBusinessPartnerId = vacancy.HrBusinessPartnerId,
                    HrBusinessPartner = Named(people, vacancy.HrBusinessPartnerId),
                    InterviewPanel = [.. vacancy.InterviewPanel],
                    InterviewPanelNames =
                    [
                        .. vacancy.InterviewPanel
                            .Select(member => people.GetValueOrDefault(member))
                            .OfType<string>(),
                    ],
                    EmploymentType = vacancy.EmploymentType,
                    Status = status,
                    HiringPriority = vacancy.HiringPriority,
                    Location = vacancy.Location,
                    Openings = vacancy.Openings,
                    SalaryMin = vacancy.SalaryMin,
                    SalaryMax = vacancy.SalaryMax,
                    SalaryBandName = vacancy.SalaryBandName,
                    Currency = vacancy.Currency,
                    JobDescription = vacancy.JobDescription,
                    JobDescriptionSource = vacancy.JobDescriptionSource,
                    JobDescriptionTemplateId = vacancy.JobDescriptionTemplateId,
                    JobDescriptionFileId = vacancy.JobDescriptionFileId,
                    DurationMonths = vacancy.DurationMonths,

                    WorkforceRequestId = vacancy.WorkforceRequestId,
                    BudgetEstimate = vacancy.BudgetEstimate,
                    Grade = vacancy.Grade,
                    CostCentreCode = vacancy.CostCentreCode,
                    BusinessUnitId = vacancy.BusinessUnitId,
                    HiringReason = vacancy.HiringReason,
                    InternalNote = vacancy.InternalNote,

                    ApprovalInstanceId = vacancy.ApprovalInstanceId,
                    Qualifications = vacancy.Qualifications,
                    RequiredSkills = [.. vacancy.RequiredSkills],
                    TargetStartDate = vacancy.TargetStartDate,
                    ExpiryDate = vacancy.ExpiryDate,
                    HasExpired = Vacancies.HasExpired(vacancy, today),

                    // Both halves matter: a held vacancy has not expired, and
                    // an expired one is not recruiting.
                    IsAcceptingApplications = Vacancies.IsRecruiting(status)
                        && !Vacancies.HasExpired(vacancy, today),

                    OpenToInternalApplicants = vacancy.OpenToInternalApplicants,

                    Stages = [.. stages],
                    Advert = vacancy.Advert,
                    ApplicationForm = [.. vacancy.ApplicationForm],
                    PostingPlatforms = [.. vacancy.PostingPlatforms],
                    FilterConstraints = [.. vacancy.FilterConstraints],
                    ScheduledPublishAt = vacancy.ScheduledPublishAt,
                    ScheduledPublishFailure = vacancy.ScheduledPublishFailure,
                    AutoCloseOnExpiry = vacancy.AutoCloseOnExpiry,
                    PublicToken = vacancy.PublicToken,
                    Pipeline = Counts(vacancy, hired, stages, mine, theirOffers, now),
                    CreatedAt = vacancy.CreatedAt,
                    PublishedAt = vacancy.PublishedAt,
                    ClosedAt = vacancy.ClosedAt,
                };
            }),
        ];
    }

    private static PipelineCountsDto Counts(
        Vacancy vacancy,
        int hired,
        IReadOnlyList<CandidateStage> stages,
        IReadOnlyList<Candidate> candidates,
        IReadOnlyList<CandidateOffer> offers,
        DateTimeOffset now) => new()
        {
            Openings = vacancy.Openings,
            Hired = hired,
            Remaining = Math.Max(0, vacancy.Openings - hired),
            Active = candidates.Count(
                candidate => candidate.Status == CandidateStatus.Active),
            Rejected = candidates.Count(
                candidate => candidate.Status == CandidateStatus.Rejected),
            Withdrawn = candidates.Count(
                candidate => candidate.Status == CandidateStatus.Withdrawn),

            // Every stage listed, including the empty ones. A column missing
            // from a board is a column that renders as nothing at all.
            ByStage = RecruitmentPipeline.Order.ToDictionary(
                stage => stage,
                stage => candidates.Count(candidate => candidate.Stage == stage)),

            // The funnel beside the board. Over this role's own stages rather than all
            // five, because a step the role does not run is not a step anybody dropped
            // out at — and the client draws what it is given.
            Reached = RecruitmentPipeline.Reached(stages, candidates),

            OffersSent = offers.Count,
            OffersAccepted = offers.Count(offer => offer.Status == OfferStatus.Accepted),
            OffersRejected = offers.Count(offer => offer.Status == OfferStatus.Rejected),
            DaysToFill = Vacancies.DaysToFill(vacancy, offers),
            DaysToFirstOffer = Vacancies.DaysToFirstOffer(vacancy, offers),
            DaysOpen = Vacancies.DaysOpen(vacancy, now),
        };

    // Whether this company asks for a role to be signed off before it is
    // advertised. Asked of the templates rather than remembered on the vacancy,
    // so turning the requirement on applies to drafts already written.
    private async Task<bool> ChainExistsAsync(CancellationToken cancellationToken) =>
        (await approvalTemplates.ListAsync(
            ApprovalDocumentTypes.JobRequisition, cancellationToken))
        .Any(template => template.IsActive);

    // The one line an approver reads in the register. Openings and employment
    // type, because three permanent engineers and one six-month contractor are
    // different decisions.
    private static string Summarise(Vacancy vacancy)
    {
        string opening = vacancy.Openings == 1 ? "1 opening" : $"{vacancy.Openings} openings";

        string term = vacancy.DurationMonths is int months
            ? $"{vacancy.EmploymentType}, {months} months"
            : vacancy.EmploymentType.ToString();

        return $"{opening} · {term}";
    }

    // Empty reads as "not set" rather than as an empty band name, which would
    // render as a blank chip on the advert.
    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Named(IReadOnlyDictionary<Guid, string> names, Guid? id) =>
        id is Guid value ? names.GetValueOrDefault(value) : null;

    private async Task<Dictionary<Guid, string>> PeopleAsync(
        IReadOnlyList<Vacancy> vacancies,
        CancellationToken cancellationToken)
    {
        List<Guid> ids =
        [
            .. vacancies
                .SelectMany(vacancy => vacancy.InterviewPanel
                    .Append(vacancy.HiringManagerId ?? Guid.Empty)
                    .Append(vacancy.ReportingManagerId ?? Guid.Empty)
                    .Append(vacancy.RecruiterId ?? Guid.Empty)
                    .Append(vacancy.HrBusinessPartnerId ?? Guid.Empty))
                .Where(id => id != Guid.Empty)
                .Distinct(),
        ];

        return ids.Count == 0
            ? []
            : await dbContext.Employees
                .AsNoTracking()
                .Where(employee => ids.Contains(employee.Id))
                .ToDictionaryAsync(
                    employee => employee.Id,
                    employee => employee.FirstName + " " + employee.LastName,
                    cancellationToken);
    }

    private Guid? UserId() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    private async Task<DateOnly> TodayAsync(CancellationToken cancellationToken) =>
        TenantClock.DayOf(timeProvider.GetUtcNow(), await ZoneAsync(cancellationToken));

    // Scoped by id, because tenants are not themselves tenant-scoped, and the
    // whole Settings object because it is jsonb behind a value converter.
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
