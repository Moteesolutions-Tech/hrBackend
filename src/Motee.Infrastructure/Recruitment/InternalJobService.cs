using Microsoft.EntityFrameworkCore;
using Motee.Application.Recruitment;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Recruitment;
using Motee.Infrastructure.Authorization;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Recruitment;

// Internal mobility: the roles staff may apply for, and the applications they make.
//
// The salary band is deliberately absent from everything this returns. An internal jobs
// board is read by the colleagues of whoever currently holds the role, and the band is
// close enough to their pay to be a disclosure nobody authorised. HR reads it on the
// requisition itself, where it is already gated.
internal sealed class InternalJobService(
    MoteeDbContext dbContext,
    EmployeeReach reach,
    TimeProvider timeProvider) : IInternalJobService
{
    public async Task<IReadOnlyList<InternalJobDto>> OpeningsAsync(
        Guid? employeeId = null,
        CancellationToken cancellationToken = default)
    {
        List<JobRequisition> openings = await dbContext.JobRequisitions
            .AsNoTracking()
            .Where(requisition => requisition.OpenToInternalApplicants
                && requisition.Status == RequisitionStatus.Approved)
            .ToListAsync(cancellationToken);

        if (openings.Count == 0)
        {
            return [];
        }

        List<Guid> departmentIds =
            [.. openings.Where(row => row.DepartmentId != null)
                .Select(row => row.DepartmentId!.Value)
                .Distinct()];

        Dictionary<Guid, string> departments = await dbContext.Departments
            .AsNoTracking()
            .Where(department => departmentIds.Contains(department.Id))
            .ToDictionaryAsync(
                department => department.Id, department => department.Name, cancellationToken);

        // Their own live applications, so the board says "applied" rather than offering
        // a button that fails.
        Dictionary<Guid, InternalApplicationStatus> mine = [];

        if (employeeId is Guid who)
        {
            List<InternalApplication> theirs = await dbContext.InternalApplications
                .AsNoTracking()
                .Where(application => application.EmployeeId == who)
                .ToListAsync(cancellationToken);

            foreach (InternalApplication application in theirs
                .Where(row => InternalApplications.IsOpen(row.Status)))
            {
                mine[application.RequisitionId] = application.Status;
            }
        }

        return
        [
            .. openings
                .OrderBy(row => row.PositionTitle)
                .Select(row => new InternalJobDto
                {
                    RequisitionId = row.Id,
                    Reference = row.Reference,
                    Title = row.PositionTitle,
                    DepartmentId = row.DepartmentId,
                    DepartmentName = row.DepartmentId is Guid id
                        ? departments.GetValueOrDefault(id)
                        : null,
                    EmploymentType = row.EmploymentType,
                    Location = row.Location,
                    Openings = row.Openings,
                    JobDescription = row.JobDescription,
                    Qualifications = row.Qualifications,
                    RequiredSkills = [.. row.RequiredSkills],
                    TargetStartDate = row.TargetStartDate,
                    ExpiryDate = row.ExpiryDate,
                    AlreadyApplied = mine.ContainsKey(row.Id),
                    MyStatus = mine.TryGetValue(row.Id, out InternalApplicationStatus status)
                        ? status
                        : null,
                }),
        ];
    }

    public async Task<InternalApplicationResult> ApplyAsync(
        Guid requisitionId,
        Guid employeeId,
        string? statement,
        CancellationToken cancellationToken = default)
    {
        JobRequisition? requisition = await dbContext.JobRequisitions
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == requisitionId, cancellationToken);

        if (requisition is null)
        {
            return InternalApplicationResult.Failed(InternalJobOutcome.NotFound);
        }

        // Both halves of the rule: a role can be flagged for internal applicants and
        // since closed, and accepting an application to a filled vacancy wastes
        // somebody's hope.
        if (!InternalApplications.AcceptsInternalApplications(
            requisition.OpenToInternalApplicants, requisition.Status))
        {
            return InternalApplicationResult.Refused(InternalApplicationRefusal.NotOpen);
        }

        if (!await dbContext.Employees.AnyAsync(
            employee => employee.Id == employeeId
                && employee.Status != EmployeeStatus.Deleted,
            cancellationToken))
        {
            return InternalApplicationResult.Failed(InternalJobOutcome.EmployeeNotFound);
        }

        // Applying twice is not two applications, and a second row would show the same
        // person twice on the shortlist.
        List<InternalApplication> existing = await dbContext.InternalApplications
            .AsNoTracking()
            .Where(application => application.EmployeeId == employeeId
                && application.RequisitionId == requisitionId)
            .ToListAsync(cancellationToken);

        if (existing.Any(application => InternalApplications.IsOpen(application.Status)))
        {
            return InternalApplicationResult.Refused(
                InternalApplicationRefusal.AlreadyApplied);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        InternalApplication row = new()
        {
            Id = Guid.NewGuid(),
            EmployeeId = employeeId,
            RequisitionId = requisitionId,
            Status = InternalApplicationStatus.Submitted,
            Statement = Trimmed(statement),
            SubmittedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };

        dbContext.InternalApplications.Add(row);

        await dbContext.SaveChangesAsync(cancellationToken);

        return InternalApplicationResult.Ok(
            await DescribeAsync(row, cancellationToken));
    }

    public async Task<IReadOnlyList<InternalApplicationDto>?> ForEmployeeAsync(
        Viewer viewer,
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        // Who has applied for what is a fact about them, and one their current manager
        // has no automatic business knowing — so this is narrowed like any other
        // personal record rather than open to whoever holds the recruitment module.
        if (!await reach.ReachesAsync(viewer, employeeId, cancellationToken))
        {
            return null;
        }

        if (!await dbContext.Employees
            .AnyAsync(employee => employee.Id == employeeId, cancellationToken))
        {
            return null;
        }

        List<InternalApplication> applications = await dbContext.InternalApplications
            .AsNoTracking()
            .Where(application => application.EmployeeId == employeeId)
            .OrderByDescending(application => application.SubmittedAt)
            .ToListAsync(cancellationToken);

        List<InternalApplicationDto> described = [];

        foreach (InternalApplication application in applications)
        {
            described.Add(await DescribeAsync(application, cancellationToken));
        }

        return described;
    }

    public async Task<InternalApplicationResult> WithdrawAsync(
        Guid applicationId,
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        InternalApplication? application = await dbContext.InternalApplications
            .FirstOrDefaultAsync(row => row.Id == applicationId, cancellationToken);

        if (application is null)
        {
            return InternalApplicationResult.Failed(InternalJobOutcome.NotFound);
        }

        if (InternalApplications.CanWithdraw(application, employeeId)
            is InternalApplicationRefusal refusal
            && refusal != InternalApplicationRefusal.None)
        {
            return InternalApplicationResult.Refused(refusal);
        }

        // Withdrawn rather than deleted: that they applied and pulled out is a fact,
        // and deleting it would let the unique index accept a third application nobody
        // could explain.
        application.Status = InternalApplicationStatus.Withdrawn;
        application.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return InternalApplicationResult.Ok(
            await DescribeAsync(application, cancellationToken));
    }

    private async Task<InternalApplicationDto> DescribeAsync(
        InternalApplication application,
        CancellationToken cancellationToken)
    {
        var requisition = await dbContext.JobRequisitions
            .AsNoTracking()
            .Where(row => row.Id == application.RequisitionId)
            .Select(row => new { row.PositionTitle, row.Reference, row.DepartmentId })
            .FirstOrDefaultAsync(cancellationToken);

        string? department = requisition?.DepartmentId is Guid departmentId
            ? await dbContext.Departments
                .AsNoTracking()
                .Where(row => row.Id == departmentId)
                .Select(row => row.Name)
                .FirstOrDefaultAsync(cancellationToken)
            : null;

        return new InternalApplicationDto
        {
            Id = application.Id,
            EmployeeId = application.EmployeeId,
            RequisitionId = application.RequisitionId,
            Title = requisition?.PositionTitle ?? string.Empty,
            Reference = requisition?.Reference,
            DepartmentName = department,
            Status = application.Status,
            Statement = application.Statement,
            DecisionNote = application.DecisionNote,
            DecidedAt = application.DecidedAt,
            SubmittedAt = application.SubmittedAt,
            IsOpen = InternalApplications.IsOpen(application.Status),
        };
    }

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
