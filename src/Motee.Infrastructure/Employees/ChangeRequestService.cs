using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Attendance;
using Motee.Application.Audit;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Domain.Audit;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Skills;
using Motee.Infrastructure.Approvals;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Employees;

// Employees asking for their own details to be corrected.
//
// The approval writes the field. That is the whole difference from what this replaces:
// the profile screen approved a change into a client-side override map laid over the
// employee it had loaded, so the record never moved and the next reader saw the old
// value. Here the decision and the write happen in one transaction, because a request
// recorded as approved whose field never changed is worse than a failure — nothing
// afterwards will notice.
internal sealed class ChangeRequestService(
    MoteeDbContext dbContext,
    ICurrentEmployee currentEmployee,
    IRequestContext requestContext,
    ApprovalAttachmentLinker evidenceLinks,
    IAuditTrail audit,
    Authorization.EmployeeReach reach,
    Attendance.WorkScheduleService workSchedules,
    TimeProvider timeProvider) : IChangeRequestService
{
    private const string Module = "organization.employees";

    // Whose requests this caller may see and decide.
    //
    // Narrowing the queue is the obvious half. The decisions are the half that matters:
    // approving applies the change to the employee record, so without this anybody
    // holding the module could write to somebody else's bank details — and the request
    // would read as properly approved afterwards.
    private IQueryable<EmployeeChangeRequest> Narrow(
        IQueryable<EmployeeChangeRequest> rows,
        Viewer viewer)
    {
        if (viewer.ReachesEveryone)
        {
            return rows;
        }

        IQueryable<Guid> reachable = reach.IdsOf(viewer);

        return rows.Where(row => reachable.Contains(row.EmployeeId));
    }

    private Guid? CurrentUser() =>
        Guid.TryParse(requestContext.UserId, out Guid userId) ? userId : null;

    public async Task<IReadOnlyList<RequestableFieldDto>> FieldsAsync(
        CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return [];
        }

        EmployeeProfile? profile = await ProfileAsync(me, tracked: false, cancellationToken);

        if (profile is null)
        {
            return [];
        }

        return
        [
            .. ProfileFields.Catalogue.Select(field => new RequestableFieldDto
            {
                Key = field.Key,
                Label = field.Label,
                Group = field.Group,
                CurrentValue = field.Read(profile),
            }),
        ];
    }

    public async Task<ChangeRequestResult> RaiseRecordAsync(
        RaiseRecordChangeRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.NoEmployeeRecord);
        }

        string? reason = Trimmed(request.Reason);

        if (reason is null)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.ReasonRequired);
        }

        if (reason.Length > ChangeRequests.LongestReason)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.ReasonTooLong);
        }

        // Shape first: a removal names a row and proposes nothing, an addition proposes a
        // row and names none, a change does both.
        //
        // A work pattern is the exception at both ends — one per person, so no row to
        // name, and always a change. ChangeRequests.IsCoherent states the same rule and
        // catches it again below; this is here so the refusal comes before the payload
        // is serialised and a row is built.
        bool shaped = request.Kind == ProfileRecordKind.WorkPattern
            ? request.Action == ProfileRecordAction.Change
                && request.RecordId is null
                && request.Record is not null
            : request.Action == ProfileRecordAction.Add
                ? request.RecordId is null && request.Record is not null
                : request.RecordId is not null
                    && (request.Action == ProfileRecordAction.Remove) != (request.Record is not null);

        if (!shaped)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.RecordRefused);
        }

        // That the row is theirs, checked now as well as at approval. Now, so somebody
        // typing a row id that is not on their profile is told at once rather than after
        // HR has read it; again later, because it can go in the meantime.
        if (request.RecordId is Guid recordId
            && !await RecordExistsAsync(request.Kind, recordId, me, cancellationToken))
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.RecordNotFound);
        }

        string? payload = request.Record is null
            ? null
            : JsonSerializer.Serialize(request.Record, RecordJson);

        if (payload is not null && payload.Length > ChangeRequests.LongestPayload)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.PayloadTooLarge);
        }

        // One open request per row. Two would leave the queue with the same decision to
        // make twice, and the second approval would either overwrite the first or apply
        // to a row the first had removed.
        //
        // Additions are exempt, and deliberately: an addition has no row yet, so there
        // is nothing for a second one to collide with. Two new skills are two different
        // things to ask for, and making somebody wait for the first to be decided before
        // asking for the second is a queue rule pretending to be a correctness rule.
        //
        // A work pattern names no row but is not exempt: there is one set of hours per
        // person, so a second request is the same decision to make twice and the second
        // approval would quietly undo the first.
        if (request.RecordId is Guid existing)
        {
            bool already = await dbContext.EmployeeChangeRequests.AnyAsync(
                row => row.EmployeeId == me
                    && row.RecordKind == request.Kind
                    && row.RecordId == existing
                    && row.Status == ChangeRequestStatus.Pending,
                cancellationToken);

            if (already)
            {
                return ChangeRequestResult.Failed(ChangeRequestOutcome.AlreadyPending);
            }
        }
        else if (request.Kind == ProfileRecordKind.WorkPattern
            && await dbContext.EmployeeChangeRequests.AnyAsync(
                row => row.EmployeeId == me
                    && row.RecordKind == ProfileRecordKind.WorkPattern
                    && row.Status == ChangeRequestStatus.Pending,
                cancellationToken))
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.AlreadyPending);
        }

        if (request.FileId is Guid fileId && !await IsEvidenceAsync(fileId, cancellationToken))
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.UnknownFile);
        }

        EmployeeChangeRequest created = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = me,
            RecordKind = request.Kind,
            RecordAction = request.Action,
            RecordId = request.RecordId,
            RecordPayload = payload,
            Reason = reason,
            FileId = request.FileId,
            Status = ChangeRequestStatus.Pending,
            RequestedByUserId = CurrentUser(),
            RequestedAt = timeProvider.GetUtcNow(),
        };

        if (!ChangeRequests.IsCoherent(created))
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.RecordRefused);
        }

        dbContext.EmployeeChangeRequests.Add(created);

        // The row's contents stay out of the audit line, for the same reason a field's
        // values do: a qualification is somebody's own detail, and spelling it into an
        // audit trail puts it somewhere with different reading rules from the profile.
        audit.Record(
            AuditAction.Create,
            Module,
            $"Change requested to {Describe(request.Kind, request.Action)}",
            entityId: created.Id,
            entityType: nameof(EmployeeChangeRequest));

        await dbContext.SaveChangesAsync(cancellationToken);

        return ChangeRequestResult.Ok(await DescribeAsync(created, cancellationToken));
    }

    private static readonly JsonSerializerOptions RecordJson = new(JsonSerializerDefaults.Web);

    // "Add a qualification", "Remove a language". What a reviewer reads in the queue, and
    // what stands in for the field label on a record request.
    internal static string Describe(ProfileRecordKind kind, ProfileRecordAction action)
    {
        string noun = kind switch
        {
            ProfileRecordKind.Qualification => "qualification",
            ProfileRecordKind.Language => "language",
            ProfileRecordKind.CareerAspiration => "career aspiration",
            ProfileRecordKind.WorkPattern => "working pattern",
            _ => "skill",
        };

        string verb = action switch
        {
            ProfileRecordAction.Add => "Add a",
            ProfileRecordAction.Remove => "Remove a",
            _ => "Change a",
        };

        return $"{verb} {noun}";
    }

    private Task<bool> RecordExistsAsync(
        ProfileRecordKind kind,
        Guid recordId,
        Guid employeeId,
        CancellationToken cancellationToken) => kind switch
        {
            ProfileRecordKind.Qualification => dbContext.EmployeeQualifications.AnyAsync(
                row => row.Id == recordId && row.EmployeeId == employeeId, cancellationToken),
            ProfileRecordKind.Language => dbContext.EmployeeLanguages.AnyAsync(
                row => row.Id == recordId && row.EmployeeId == employeeId, cancellationToken),
            ProfileRecordKind.CareerAspiration => dbContext.EmployeeCareerAspirations.AnyAsync(
                row => row.Id == recordId && row.EmployeeId == employeeId, cancellationToken),

            // Never asked: a work-pattern request carries no row id, so there is nothing
            // to look for. Answered false rather than true, so a row id that reached here
            // somehow is refused instead of waved through.
            ProfileRecordKind.WorkPattern => Task.FromResult(false),
            _ => dbContext.EmployeeSkills.AnyAsync(
                row => row.Id == recordId && row.EmployeeId == employeeId, cancellationToken),
        };

    public async Task<ChangeRequestResult> RaiseAsync(
        RaiseChangeRequest request,
        CancellationToken cancellationToken = default)
    {
        if (await currentEmployee.IdAsync(cancellationToken) is not Guid me)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.NoEmployeeRecord);
        }

        ProfileField? field = ProfileFields.Find(request.Field);

        if (field is null)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.FieldNotRequestable);
        }

        string? reason = Trimmed(request.Reason);

        if (reason is null)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.ReasonRequired);
        }

        if (reason.Length > ChangeRequests.LongestReason)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.ReasonTooLong);
        }

        EmployeeProfile? profile = await ProfileAsync(me, tracked: false, cancellationToken);

        if (profile is null)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.NoEmployeeRecord);
        }

        string? current = field.Read(profile);
        string? wanted = Trimmed(request.RequestedValue);

        // Nothing to decide. Without this the queue fills with requests whose approval
        // changes nothing, and HR has to open each one to find that out.
        if (string.Equals(current, wanted, StringComparison.Ordinal))
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.NoChange);
        }

        // One pending request per field per person. Two would leave the queue with the
        // same decision to make twice, and whichever was approved second would silently
        // overwrite the first.
        bool already = await dbContext.EmployeeChangeRequests.AnyAsync(
            row => row.EmployeeId == me
                && row.Field == field.Key
                && row.Status == ChangeRequestStatus.Pending,
            cancellationToken);

        if (already)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.AlreadyPending);
        }

        if (request.FileId is Guid fileId && !await IsEvidenceAsync(fileId, cancellationToken))
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.UnknownFile);
        }

        // The photo is the one field whose value is itself a file, so the value needs the
        // same question asked of it that the evidence above does.
        if (string.Equals(field.Key, ProfileFields.PhotoKey, StringComparison.Ordinal)
            && !await IsOwnPhotoAsync(wanted, me, cancellationToken))
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.UnknownFile);
        }

        EmployeeChangeRequest row = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = me,
            Field = field.Key,

            // The key, not what the caller sent: "FirstName" and "firstName" are the
            // same field, and storing the caller's spelling would make the history
            // depend on which client wrote it.
            RequestedValue = wanted,
            CurrentValue = current,
            Reason = reason,
            FileId = request.FileId,
            Status = ChangeRequestStatus.Pending,
            RequestedByUserId = CurrentUser(),
            RequestedAt = timeProvider.GetUtcNow(),
        };

        dbContext.EmployeeChangeRequests.Add(row);

        // The values are deliberately not in the description. A change request is about
        // somebody's own details — a maiden name, a home address — and spelling the old
        // and new values into an audit line would put them somewhere with different
        // reading rules from the record itself.
        audit.Record(
            AuditAction.Create,
            Module,
            $"Change requested to {field.Label}",
            entityId: row.Id,
            entityType: nameof(EmployeeChangeRequest));

        await dbContext.SaveChangesAsync(cancellationToken);

        return ChangeRequestResult.Ok(await DescribeAsync(row, cancellationToken));
    }

    // No Viewer here, deliberately: withdrawing is narrowed to the one person it can
    // ever be for, and that is checked below against the employee rather than the
    // account. A data scope would be the wrong instrument — an HR viewer reaching
    // everybody must still not withdraw somebody else's request on their behalf.
    public async Task<ChangeRequestResult> WithdrawAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        EmployeeChangeRequest? row = await dbContext.EmployeeChangeRequests
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (row is null)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.NotFound);
        }

        // Theirs to withdraw, and only theirs. Checked against the employee rather than
        // the account, so somebody who signed in on a new account still owns the
        // requests made about their own record.
        if (await currentEmployee.IdAsync(cancellationToken) != row.EmployeeId)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.NotTheRequester);
        }

        if (!ChangeRequests.IsOpen(row.Status))
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.AlreadyDecided);
        }

        row.Status = ChangeRequestStatus.Withdrawn;
        row.DecidedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return ChangeRequestResult.Ok(await DescribeAsync(row, cancellationToken));
    }

    public async Task<IReadOnlyList<ChangeRequestDto>> MineAsync(
        CancellationToken cancellationToken = default) =>
        await currentEmployee.IdAsync(cancellationToken) is Guid me
            ? await ForEmployeeAsync(me, cancellationToken)
            : [];

    public async Task<IReadOnlyList<ChangeRequestDto>> ForEmployeeAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        List<EmployeeChangeRequest> rows = await dbContext.EmployeeChangeRequests
            .AsNoTracking()
            .Where(row => row.EmployeeId == employeeId)
            .OrderByDescending(row => row.RequestedAt)
            .ThenByDescending(row => row.Id)
            .ToListAsync(cancellationToken);

        return await DescribeAsync(rows, cancellationToken);
    }

    public async Task<PagedResult<ChangeRequestDto>> ListAsync(
        ChangeRequestQuery query,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        // Narrowed before the query's own filters, so a query naming somebody out of
        // reach narrows an already-narrowed set to nothing rather than widening it.
        IQueryable<EmployeeChangeRequest> matching = Narrow(
            dbContext.EmployeeChangeRequests.AsNoTracking(), viewer);

        if (query.Status is ChangeRequestStatus status)
        {
            matching = matching.Where(row => row.Status == status);
        }

        if (query.EmployeeId is Guid employeeId)
        {
            matching = matching.Where(row => row.EmployeeId == employeeId);
        }

        int total = await matching.CountAsync(cancellationToken);

        // Oldest first, unlike the register: this is a queue to work through, and the
        // request that has been waiting longest is the one to decide next.
        List<EmployeeChangeRequest> page = await matching
            .OrderBy(row => row.RequestedAt)
            .ThenBy(row => row.Id)
            .Skip(query.Skip)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        return new PagedResult<ChangeRequestDto>
        {
            Items = await DescribeAsync(page, cancellationToken),
            Page = query.Page,
            PageSize = query.PageSize,
            TotalItems = total,
        };
    }

    // Applying a record request: the row goes in, changes or goes, in the same
    // transaction as the decision. Same reasoning as the field path — a request recorded
    // as approved whose row never moved is worse than a failure, because nothing
    // afterwards will notice.
    private async Task<ChangeRequestResult> ApproveRecordAsync(
        EmployeeChangeRequest row,
        ProfileRecordKind kind,
        string? note,
        CancellationToken cancellationToken)
    {
        ProfileRecordAction action = row.RecordAction ?? ProfileRecordAction.Change;

        ProfileRecordPayload? payload = Read(row.RecordPayload);

        if (action != ProfileRecordAction.Remove && payload is null)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.RecordRefused);
        }

        // Checked again here, not only at raising. HR or the employee may have deleted
        // the row in the meantime, and applying a change to a row that is gone would
        // silently create one — with the employee's proposed contents and none of the
        // fields they were not allowed to set.
        if (row.RecordId is Guid recordId
            && !await RecordExistsAsync(kind, recordId, row.EmployeeId, cancellationToken))
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.RecordNotFound);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        ChangeRequestOutcome applied = await ApplyRecordAsync(
            kind, action, row, payload, now, cancellationToken);

        if (applied != ChangeRequestOutcome.Succeeded)
        {
            // Nothing is saved and the request stays pending, like a refused field value:
            // an unapplicable row is something to go back to the employee about rather
            // than a decision to record.
            return ChangeRequestResult.Failed(applied);
        }

        row.Status = ChangeRequestStatus.Approved;
        row.DecidedByUserId = CurrentUser();
        row.DecidedAt = now;
        row.DecisionNote = Trimmed(note);

        audit.Record(
            AuditAction.Update,
            Module,
            $"Approved: {Describe(kind, action)}",
            entityId: row.Id,
            entityType: nameof(EmployeeChangeRequest));

        await dbContext.SaveChangesAsync(cancellationToken);

        return ChangeRequestResult.Ok(await DescribeAsync(row, cancellationToken));
    }

    private async Task<ChangeRequestOutcome> ApplyRecordAsync(
        ProfileRecordKind kind,
        ProfileRecordAction action,
        EmployeeChangeRequest row,
        ProfileRecordPayload? payload,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        switch (kind)
        {
            case ProfileRecordKind.Qualification:
            {
                if (action == ProfileRecordAction.Remove)
                {
                    dbContext.EmployeeQualifications.RemoveRange(
                        await dbContext.EmployeeQualifications
                            .Where(record => record.Id == row.RecordId)
                            .ToListAsync(cancellationToken));

                    return ChangeRequestOutcome.Succeeded;
                }

                // A qualification with no title is not a qualification. Checked here
                // rather than at raising, so a reviewer sees what was asked for.
                if (Trimmed(payload!.Title) is not string title)
                {
                    return ChangeRequestOutcome.RecordRefused;
                }

                EmployeeQualification record = action == ProfileRecordAction.Add
                    ? NewQualification(row.EmployeeId, now)
                    : await dbContext.EmployeeQualifications
                        .FirstAsync(candidate => candidate.Id == row.RecordId, cancellationToken);

                record.Kind = payload.QualificationKind ?? record.Kind;
                record.Title = title;
                record.Institution = Trimmed(payload.Institution);
                record.FieldOfStudy = Trimmed(payload.FieldOfStudy);
                record.Grade = Trimmed(payload.Grade);
                record.AwardedOn = payload.AwardedOn;
                record.ExpiresOn = payload.ExpiresOn;
                record.DocumentFileId = payload.DocumentFileId;
                record.Notes = Trimmed(payload.Notes);
                record.UpdatedAt = now;

                // Back to self-declared on a change, and never set to Verified by this
                // path.
                //
                // The verification attested to the claim as it was. Somebody who gets
                // "BSc, 2:2" verified and then has the grade changed to a 2:1 would
                // otherwise hold a verified 2:1 nobody checked — the one thing a
                // verification exists to prevent. A Rejected one goes back too: a
                // finding about the old claim is not a finding about the corrected one.
                //
                // An addition is self-declared already, so this only bites where it
                // should.
                record.Verification = QualificationVerification.SelfDeclared;

                return ChangeRequestOutcome.Succeeded;
            }

            case ProfileRecordKind.Language:
            {
                if (action == ProfileRecordAction.Remove)
                {
                    dbContext.EmployeeLanguages.RemoveRange(
                        await dbContext.EmployeeLanguages
                            .Where(record => record.Id == row.RecordId)
                            .ToListAsync(cancellationToken));

                    return ChangeRequestOutcome.Succeeded;
                }

                if (Trimmed(payload!.Language) is not string language)
                {
                    return ChangeRequestOutcome.RecordRefused;
                }

                EmployeeLanguage record = action == ProfileRecordAction.Add
                    ? NewLanguage(row.EmployeeId, now)
                    : await dbContext.EmployeeLanguages
                        .FirstAsync(candidate => candidate.Id == row.RecordId, cancellationToken);

                record.Language = language;
                record.Proficiency = payload.LanguageProficiency ?? record.Proficiency;
                record.UpdatedAt = now;

                return ChangeRequestOutcome.Succeeded;
            }

            case ProfileRecordKind.CareerAspiration:
            {
                if (action == ProfileRecordAction.Remove)
                {
                    dbContext.EmployeeCareerAspirations.RemoveRange(
                        await dbContext.EmployeeCareerAspirations
                            .Where(record => record.Id == row.RecordId)
                            .ToListAsync(cancellationToken));

                    return ChangeRequestOutcome.Succeeded;
                }

                if (Trimmed(payload!.Aspiration) is not string aspiration)
                {
                    return ChangeRequestOutcome.RecordRefused;
                }

                EmployeeCareerAspiration record = action == ProfileRecordAction.Add
                    ? NewAspiration(row.EmployeeId, now)
                    : await dbContext.EmployeeCareerAspirations
                        .FirstAsync(candidate => candidate.Id == row.RecordId, cancellationToken);

                record.Aspiration = aspiration;
                record.TargetRole = Trimmed(payload.TargetRole);
                record.Timeframe = payload.Timeframe ?? record.Timeframe;
                record.Mobility = payload.Mobility ?? record.Mobility;
                record.DevelopmentNeeds = Trimmed(payload.DevelopmentNeeds);
                record.UpdatedAt = now;

                return ChangeRequestOutcome.Succeeded;
            }

            case ProfileRecordKind.WorkPattern:
            {
                // Staged, not saved. The hours and the decision that granted them go in
                // as one write with everything else here, so there is no moment where
                // somebody's week has changed and nothing records why.
                Employee? employee = await dbContext.Employees
                    .FirstOrDefaultAsync(
                        candidate => candidate.Id == row.EmployeeId, cancellationToken);

                if (employee is null)
                {
                    return ChangeRequestOutcome.RecordRefused;
                }

                // One or the other. Asking for the late shift and for half past nine on
                // Mondays is two different requests, and picking one of them for them is
                // worse than telling them to ask again.
                bool shared = payload!.WorkScheduleId is not null;
                bool own = payload.Days is not null;

                if (shared == own)
                {
                    return ChangeRequestOutcome.RecordRefused;
                }

                WorkScheduleOutcome outcome;

                if (shared)
                {
                    outcome = await workSchedules.StageSharedPatternAsync(
                        employee, payload.WorkScheduleId, cancellationToken);
                }
                else
                {
                    OwnHoursRequest hours = new()
                    {
                        Days = payload.Days!,
                        BreakMinutes = payload.BreakMinutes ?? 0,
                    };

                    if (payload.GraceMinutes is int grace)
                    {
                        hours = hours with { GraceMinutes = grace };
                    }

                    outcome = await workSchedules.StageOwnHoursAsync(
                        employee, hours, now, cancellationToken);
                }

                // The same rules a pattern saved by HR is held to. Hours nothing can
                // judge a punch against must not get in through an approval either.
                return outcome == WorkScheduleOutcome.Succeeded
                    ? ChangeRequestOutcome.Succeeded
                    : ChangeRequestOutcome.RecordRefused;
            }

            default:
            {
                if (action == ProfileRecordAction.Remove)
                {
                    dbContext.EmployeeSkills.RemoveRange(
                        await dbContext.EmployeeSkills
                            .Where(record => record.Id == row.RecordId)
                            .ToListAsync(cancellationToken));

                    return ChangeRequestOutcome.Succeeded;
                }

                // The skill has to exist in this company's catalogue. Without the check
                // an approval would write a row pointing at nothing, and the skills-gap
                // report counts those.
                if (payload!.SkillId is not Guid skillId
                    || !await dbContext.Skills.AnyAsync(
                        skill => skill.Id == skillId, cancellationToken))
                {
                    return ChangeRequestOutcome.RecordRefused;
                }

                EmployeeSkill record = action == ProfileRecordAction.Add
                    ? NewSkill(row.EmployeeId, now)
                    : await dbContext.EmployeeSkills
                        .FirstAsync(candidate => candidate.Id == row.RecordId, cancellationToken);

                record.SkillId = skillId;
                record.Proficiency = payload.SkillProficiency ?? record.Proficiency;
                record.Notes = Trimmed(payload.Notes);
                record.UpdatedAt = now;

                // LastAssessedOn is untouched, for the same reason as a qualification's
                // verification: when somebody last checked is not something the claimant
                // sets by claiming.
                return ChangeRequestOutcome.Succeeded;
            }
        }
    }

    private EmployeeQualification NewQualification(Guid employeeId, DateTimeOffset now)
    {
        EmployeeQualification record = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = employeeId,
            Title = string.Empty,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.EmployeeQualifications.Add(record);

        return record;
    }

    private EmployeeLanguage NewLanguage(Guid employeeId, DateTimeOffset now)
    {
        EmployeeLanguage record = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = employeeId,
            Language = string.Empty,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.EmployeeLanguages.Add(record);

        return record;
    }

    private EmployeeCareerAspiration NewAspiration(Guid employeeId, DateTimeOffset now)
    {
        EmployeeCareerAspiration record = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = employeeId,
            Aspiration = string.Empty,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.EmployeeCareerAspirations.Add(record);

        return record;
    }

    private EmployeeSkill NewSkill(Guid employeeId, DateTimeOffset now)
    {
        EmployeeSkill record = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = employeeId,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.EmployeeSkills.Add(record);

        return record;
    }

    // A payload nobody can parse leaves the request readable rather than making the queue
    // unopenable. It cannot be applied — the callers above refuse on null — which is the
    // right outcome for a row whose contents are unreadable.
    private static ProfileRecordPayload? Read(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ProfileRecordPayload>(stored, RecordJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<ChangeRequestResult> ApproveAsync(
        Guid id,
        Viewer viewer,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        // Out of reach reads as not found, and nothing is written. Same reasoning as the
        // queue: saying "you may not decide this one" confirms whose it is.
        EmployeeChangeRequest? row = await Narrow(dbContext.EmployeeChangeRequests, viewer)
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (row is null)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.NotFound);
        }

        if (!ChangeRequests.IsOpen(row.Status))
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.AlreadyDecided);
        }

        // A record request takes the other path entirely: there is no catalogue field to
        // find and no profile to write, so everything below would be asking the wrong
        // questions of it.
        if (row.RecordKind is ProfileRecordKind kind)
        {
            return await ApproveRecordAsync(row, kind, note, cancellationToken);
        }

        // Re-found in the catalogue rather than trusted from the row. A field removed
        // from the whitelist since the request was raised must not be writable by
        // approving something old.
        ProfileField? field = ProfileFields.Find(row.Field);

        if (field is null)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.FieldNotRequestable);
        }

        EmployeeProfile? profile = await ProfileAsync(
            row.EmployeeId, tracked: true, cancellationToken);

        if (profile is null)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.NotFound);
        }

        // Re-asked rather than trusted from the raise, for the same reason the field is
        // re-found in the catalogue above: the file may have gone in between, and an
        // approval that writes an id resolving to nothing is a silent one.
        if (string.Equals(field.Key, ProfileFields.PhotoKey, StringComparison.Ordinal)
            && !await IsOwnPhotoAsync(row.RequestedValue, row.EmployeeId, cancellationToken))
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.UnknownFile);
        }

        ProfileFieldOutcome applied = field.Apply(profile, row.RequestedValue);

        if (applied != ProfileFieldOutcome.Applied)
        {
            // Nothing is saved. The request stays pending, because a refused value is
            // something to go back to the employee about rather than a decision.
            return ChangeRequestResult.Failed(
                ChangeRequestOutcome.ValueRefused,
                Explain(field, applied, row.RequestedValue));
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        profile.Employee.UpdatedAt = now;
        profile.Bank.UpdatedAt = now;
        profile.Identity.UpdatedAt = now;

        row.Status = ChangeRequestStatus.Approved;
        row.DecidedByUserId = CurrentUser();
        row.DecidedAt = timeProvider.GetUtcNow();
        row.DecisionNote = Trimmed(note);

        audit.Record(
            AuditAction.Approve,
            Module,
            $"Change to {field.Label} approved",
            entityId: row.Id,
            entityType: nameof(EmployeeChangeRequest));

        // One SaveChanges for the decision and the write together. Two would leave a
        // window where the request reads approved and the record still holds the old
        // value, and nothing would ever come back to finish it.
        await dbContext.SaveChangesAsync(cancellationToken);

        return ChangeRequestResult.Ok(await DescribeAsync(row, cancellationToken));
    }

    public async Task<ChangeRequestResult> RejectAsync(
        Guid id,
        string reason,
        Viewer viewer,
        CancellationToken cancellationToken = default)
    {
        string? note = Trimmed(reason);

        if (note is null)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.NoteRequired);
        }

        if (note.Length > ChangeRequests.LongestNote)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.ReasonTooLong);
        }

        EmployeeChangeRequest? row = await Narrow(dbContext.EmployeeChangeRequests, viewer)
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (row is null)
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.NotFound);
        }

        if (!ChangeRequests.IsOpen(row.Status))
        {
            return ChangeRequestResult.Failed(ChangeRequestOutcome.AlreadyDecided);
        }

        row.Status = ChangeRequestStatus.Rejected;
        row.DecidedByUserId = CurrentUser();
        row.DecidedAt = timeProvider.GetUtcNow();
        row.DecisionNote = note;

        audit.Record(
            AuditAction.Reject,
            Module,
            $"Change to {ProfileFields.Find(row.Field)?.Label ?? row.Field} rejected",
            entityId: row.Id,
            entityType: nameof(EmployeeChangeRequest));

        await dbContext.SaveChangesAsync(cancellationToken);

        return ChangeRequestResult.Ok(await DescribeAsync(row, cancellationToken));
    }

    private static string Explain(
        ProfileField field,
        ProfileFieldOutcome outcome,
        string? value = null) =>
        outcome switch
        {
            ProfileFieldOutcome.Required =>
                $"{field.Label} cannot be left empty.",
            ProfileFieldOutcome.TooLong =>
                $"{field.Label} is longer than the record allows.",
            ProfileFieldOutcome.NotADate =>
                $"{field.Label} has to be a date, written as YYYY-MM-DD.",
            ProfileFieldOutcome.OutOfRange =>
                $"{field.Label} cannot be in the future.",
            ProfileFieldOutcome.NotAFile =>
                $"{field.Label} has to be the id of a file that was uploaded first.",
            // The field's own wording, because "wrong format" means something different
            // for an email than for a national identity number.
            ProfileFieldOutcome.WrongFormat =>
                field.Shape?.Invoke(value) ?? NationalIdentifiers.Malformed,
            _ => $"{field.Label} could not be updated.",
        };

    private async Task<bool> IsEvidenceAsync(Guid fileId, CancellationToken cancellationToken) =>
        await dbContext.StoredFiles.AnyAsync(
            file => file.Id == fileId && file.Purpose == FilePurpose.ProfileChangeEvidence,
            cancellationToken);

    // Whether a value sent for the photo field names a photo uploaded for that person.
    //
    // Asked on the way in and again on the way out. The raise is the useful refusal —
    // the employee finds out while they are looking at the screen — and the approval is
    // the one that matters, because the file could have gone in between and writing an id
    // that resolves to nothing leaves a person with no picture and nothing to explain it.
    //
    // A blank value is a request to take the photo down and names no file, so it passes.
    // Anything that is not a guid is left to the catalogue, which refuses it by parse.
    private async Task<bool> IsOwnPhotoAsync(
        string? value,
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (!Guid.TryParse(value.Trim(), out Guid fileId))
        {
            return false;
        }

        // Owned by that employee, not merely uploaded by anybody in the company. The
        // upload route takes the owner from the caller without checking it, so this is
        // the check that stops one person's request carrying another person's file — and
        // with it a signed link to that file, issued from the directory.
        return await dbContext.StoredFiles.AnyAsync(
            file => file.Id == fileId
                && file.Purpose == FilePurpose.EmployeeAvatar
                && file.OwnerId == employeeId,
            cancellationToken);
    }

    private async Task<ChangeRequestDto> DescribeAsync(
        EmployeeChangeRequest row,
        CancellationToken cancellationToken) =>
        (await DescribeAsync([row], cancellationToken))[0];

    private async Task<List<ChangeRequestDto>> DescribeAsync(
        IReadOnlyList<EmployeeChangeRequest> rows,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        List<Guid> employeeIds = [.. rows.Select(row => row.EmployeeId).Distinct()];

        Dictionary<Guid, string> people = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => employeeIds.Contains(employee.Id))
            .ToDictionaryAsync(
                employee => employee.Id,
                employee => employee.FirstName + " " + employee.LastName,
                cancellationToken);

        // Names read from the accounts rather than stored on the row, so a name change
        // follows the person instead of freezing at the moment they decided.
        List<Guid> userIds =
        [
            .. rows.Where(row => row.RequestedByUserId is not null)
                .Select(row => row.RequestedByUserId!.Value),
            .. rows.Where(row => row.DecidedByUserId is not null)
                .Select(row => row.DecidedByUserId!.Value),
        ];

        Dictionary<Guid, string> accounts = userIds.Count == 0
            ? []
            : await dbContext.Users
                .AsNoTracking()
                .Where(user => userIds.Contains(user.Id))
                .ToDictionaryAsync(
                    user => user.Id,
                    user => user.FirstName + " " + user.LastName,
                    cancellationToken);

        IReadOnlyDictionary<Guid, string> urls = await evidenceLinks.UrlsForAsync(
            rows.Where(row => row.FileId is not null).Select(row => row.FileId!.Value),
            cancellationToken);

        return
        [
            .. rows.Select(row => new ChangeRequestDto
            {
                Id = row.Id,
                EmployeeId = row.EmployeeId,
                EmployeeName = people.GetValueOrDefault(row.EmployeeId, "Unknown"),
                Field = row.Field,

                // From the catalogue, falling back to the stored key for a field that
                // has since been withdrawn from it — the history still has to read. On a
                // record request there is no field, so the kind and action name it.
                Label = row.RecordKind is ProfileRecordKind kind
                    ? Describe(kind, row.RecordAction ?? ProfileRecordAction.Change)
                    : ProfileFields.Find(row.Field)?.Label ?? row.Field ?? "Unknown",
                CurrentValue = row.CurrentValue,
                RequestedValue = row.RequestedValue,
                RecordKind = row.RecordKind,
                RecordAction = row.RecordAction,
                RecordId = row.RecordId,
                Record = Read(row.RecordPayload),
                Reason = row.Reason,
                FileId = row.FileId,
                FileUrl = row.FileId is Guid fileId
                    ? urls.GetValueOrDefault(fileId)
                    : null,
                Status = row.Status,
                RequestedByName = row.RequestedByUserId is Guid requester
                    ? accounts.GetValueOrDefault(requester)
                    : null,
                RequestedAt = row.RequestedAt,
                DecidedByName = row.DecidedByUserId is Guid decider
                    ? accounts.GetValueOrDefault(decider)
                    : null,
                DecidedAt = row.DecidedAt,
                DecisionNote = row.DecisionNote,
            }),
        ];
    }

    // An employee and the two one-per-person blocks beside them.
    //
    // Bank details and identity documents are created on demand, the same way the
    // profile form creates them, so every field in the catalogue has somewhere to read
    // from and write to. Created rather than treated as missing: a request to set a
    // national ID number on somebody who has never had one is the ordinary case, not an
    // error, and a null block would make the catalogue's reads conditional.
    //
    // `tracked` because reading for a form and writing on approval want different
    // things: an untracked read for the field list, a tracked one when a value is about
    // to be applied and saved.
    private async Task<EmployeeProfile?> ProfileAsync(
        Guid employeeId,
        bool tracked,
        CancellationToken cancellationToken)
    {
        IQueryable<Employee> employees = tracked
            ? dbContext.Employees
            : dbContext.Employees.AsNoTracking();

        Employee? employee = await employees
            .FirstOrDefaultAsync(row => row.Id == employeeId, cancellationToken);

        if (employee is null)
        {
            return null;
        }

        IQueryable<EmployeeBankDetails> banks = tracked
            ? dbContext.EmployeeBankDetails
            : dbContext.EmployeeBankDetails.AsNoTracking();

        EmployeeBankDetails bank =
            await banks.FirstOrDefaultAsync(
                row => row.EmployeeId == employeeId, cancellationToken)
            ?? NewBank(employeeId, tracked);

        IQueryable<EmployeeIdentityDocuments> identities = tracked
            ? dbContext.EmployeeIdentityDocuments
            : dbContext.EmployeeIdentityDocuments.AsNoTracking();

        EmployeeIdentityDocuments identity =
            await identities.FirstOrDefaultAsync(
                row => row.EmployeeId == employeeId, cancellationToken)
            ?? NewIdentity(employeeId, tracked);

        return new EmployeeProfile(employee, bank, identity);
    }

    // Added to the context only on the tracked path. An untracked read is answering
    // "what does this field hold" for a form, and inserting an empty block as a
    // side effect of drawing a page would leave a row per employee who ever opened it.
    private EmployeeBankDetails NewBank(Guid employeeId, bool tracked)
    {
        EmployeeBankDetails row = new() { Id = Guid.NewGuid(), EmployeeId = employeeId };

        if (tracked)
        {
            dbContext.EmployeeBankDetails.Add(row);
        }

        return row;
    }

    private EmployeeIdentityDocuments NewIdentity(Guid employeeId, bool tracked)
    {
        EmployeeIdentityDocuments row = new() { Id = Guid.NewGuid(), EmployeeId = employeeId };

        if (tracked)
        {
            dbContext.EmployeeIdentityDocuments.Add(row);
        }

        return row;
    }

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
