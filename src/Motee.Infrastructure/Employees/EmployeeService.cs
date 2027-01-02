using Microsoft.EntityFrameworkCore;
using Motee.Application.Assets;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Domain.Audit;
using Motee.Domain.Authorization;
using Motee.Domain.Common;
using Motee.Domain.Contracts;
using Motee.Domain.Employees;
using Motee.Domain.Files;
using Motee.Domain.Onboarding;
using Motee.Domain.Organisation;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Employees;

internal sealed class EmployeeService(
    MoteeDbContext dbContext,
    Application.Tenancy.ICurrentTenant currentTenant,
    IAssetService assets,
    AvatarLinker avatars,
    Application.Onboarding.IOnboardingService onboarding,
    Application.Onboarding.IOnboardingDay day,
    Authorization.EmployeeReach reach,
    Application.Compensation.ICompensationService compensation,
    Application.Organisation.IBranchMoveService branchMoves,
    Common.AccountDoor accounts,
    Application.Approvals.IApprovalService approvals,
    Application.Audit.IAuditTrail audit,
    TimeProvider timeProvider) : IEmployeeService
{
    public async Task<PagedResult<EmployeeListItemDto>> ListAsync(
        EmployeeQuery query,
        CancellationToken cancellationToken = default)
    {
        IQueryable<Employee> matching = Filter(query);

        int total = await matching.CountAsync(cancellationToken);

        List<EmployeeListItemDto> items = await ProjectList(matching)
            .Skip(query.Skip)
            .Take(query.PageSize)
            .ToListAsync(cancellationToken);

        items = await WithAvatarsAsync(items, cancellationToken);
        items = await WithSkillsAsync(items, cancellationToken);
        items = WithAccountStatus(items);

        return new PagedResult<EmployeeListItemDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.PageSize,
            TotalItems = total,
        };
    }

    // Skills are read here too, not only on the paged list, so that the same DTO does
    // not mean two different things depending on which read produced it. One extra
    // query over the rows being returned.
    public async Task<IReadOnlyList<EmployeeListItemDto>> ExportAsync(
        EmployeeQuery query,
        CancellationToken cancellationToken = default) =>
        WithAccountStatus(
            await WithSkillsAsync(
                await ProjectList(Filter(query)).ToListAsync(cancellationToken),
                cancellationToken));

    public async Task<EmployeeStatsDto> StatsAsync(
        EmployeeQuery query,
        CancellationToken cancellationToken = default)
    {
        // Grouped in the database. Counting each status with its own query would be
        // one round trip per tab, and the totals could disagree if a record moved
        // between them mid-flight.
        Dictionary<EmployeeStatus, int> counted = await Matching(query)
            .GroupBy(employee => employee.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.Status, row => row.Count, cancellationToken);

        return new EmployeeStatsDto
        {
            Headcount = counted
                .Where(entry => entry.Key != EmployeeStatus.Deleted)
                .Sum(entry => entry.Value),
            ByStatus =
            [
                .. Enum.GetValues<EmployeeStatus>().Select(status => new EmployeeStatusCount
                {
                    Status = status,
                    Count = counted.GetValueOrDefault(status),
                }),
            ],
        };
    }

    public async Task<PagedResult<DirectoryEntryDto>> DirectoryAsync(
        DirectoryQuery query,
        CancellationToken cancellationToken = default)
    {
        // The tenant query filter is the only narrowing here, and it is the only one
        // wanted — see IEmployeeService.DirectoryAsync. Narrow() is deliberately not
        // called: passing a Viewer through would make this the register again.
        IQueryable<Employee> matching = dbContext.Employees
            .AsNoTracking()
            .Where(employee => EmployeeLifecycle.InPost.Contains(employee.Status));

        if (query.DepartmentId is Guid departmentId)
        {
            matching = matching.Where(employee => employee.DepartmentId == departmentId);
        }

        if (query.BranchId is Guid branchId)
        {
            matching = matching.Where(employee => employee.BranchId == branchId);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            string pattern = $"%{EscapeLike(query.Search.Trim())}%";

            // Name, job title and department: the three things somebody types when they
            // are looking for a person whose name they half remember. Not the email,
            // which would turn the directory into a way of confirming an address
            // somebody already had a guess at.
            matching = matching.Where(employee =>
                EF.Functions.ILike(employee.FirstName, pattern, @"\")
                || EF.Functions.ILike(employee.LastName, pattern, @"\")
                || (employee.JobTitle != null
                    && EF.Functions.ILike(employee.JobTitle, pattern, @"\"))
                || dbContext.Departments.Any(department =>
                    department.Id == employee.DepartmentId
                    && EF.Functions.ILike(department.Name, pattern, @"\")));
        }

        int total = await matching.CountAsync(cancellationToken);

        List<DirectoryEntryDto> items = await matching
            .OrderBy(employee => employee.FirstName)
            .ThenBy(employee => employee.LastName)
            .Skip(query.Skip)
            .Take(query.PageSize)
            .Select(employee => new DirectoryEntryDto
            {
                Id = employee.Id,
                Name = employee.FirstName + " " + employee.LastName,
                Initials = employee.FirstName.Substring(0, 1) + employee.LastName.Substring(0, 1),
                AvatarFileId = employee.AvatarFileId,
                Email = employee.Email,
                JobTitle = employee.JobTitle,
                DepartmentId = employee.DepartmentId,
                Department = dbContext.Departments
                    .Where(department => department.Id == employee.DepartmentId)
                    .Select(department => department.Name)
                    .FirstOrDefault(),
                BranchId = employee.BranchId,
                BranchName = dbContext.Branches
                    .Where(branch => branch.Id == employee.BranchId)
                    .Select(branch => branch.Name)
                    .FirstOrDefault(),
                ManagerId = employee.ManagerId,
                ManagerName = dbContext.Employees
                    .Where(manager => manager.Id == employee.ManagerId)
                    .Select(manager => manager.FirstName + " " + manager.LastName)
                    .FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);

        IReadOnlyDictionary<Guid, string> urls = await avatars.UrlsForAsync(
            items.Select(item => item.AvatarFileId), cancellationToken);

        return new PagedResult<DirectoryEntryDto>
        {
            Items = urls.Count == 0
                ? items
                :
                [
                    .. items.Select(item =>
                        item.AvatarFileId is Guid id && urls.TryGetValue(id, out string? url)
                            ? item with { AvatarUrl = url }
                            : item),
                ],
            Page = query.Page,
            PageSize = query.PageSize,
            TotalItems = total,
        };
    }

    // Shared by the list and the export so the two can never disagree about which
    // rows the user is looking at.
    private IQueryable<Employee> Filter(EmployeeQuery query)
    {
        IQueryable<Employee> employees = Matching(query);

        employees = query.Status is EmployeeStatus status
            ? employees.Where(employee => employee.Status == status)

            // Deleted rows live behind their own tab, so they stay out of the default
            // list and out of headcount.
            : employees.Where(employee => employee.Status != EmployeeStatus.Deleted);

        return query.AccountStatus is AccountStatus account
            ? OfAccountStatus(employees, account)
            : employees;
    }

    // The account side, narrowed in the database.
    //
    // The same two facts AccountAccess.Status reads — an account attached here, and an
    // outstanding invitation — but asked as SQL, because the whole point of the filter is
    // that "imported and never signed in" comes back as a page of results rather than as
    // every employee in the company read and then thrown away. The restatement is the
    // cost of that, so the four cases are kept in the enum's order and pinned by tests
    // that assert the filter agrees with the status on the rows.
    private IQueryable<Employee> OfAccountStatus(
        IQueryable<Employee> employees,
        AccountStatus status)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        return status switch
        {
            AccountStatus.NotInvited => employees.Where(employee =>
                !dbContext.TenantMemberships.Any(membership =>
                    membership.EmployeeId == employee.Id
                    && membership.TenantId == employee.TenantId)
                && !dbContext.EmployeeInvitations.Any(invitation =>
                    invitation.EmployeeId == employee.Id
                    && invitation.ConsumedAt == null
                    && invitation.RevokedAt == null)),

            AccountStatus.Invited => employees.Where(employee =>
                !dbContext.TenantMemberships.Any(membership =>
                    membership.EmployeeId == employee.Id
                    && membership.TenantId == employee.TenantId)
                && dbContext.EmployeeInvitations.Any(invitation =>
                    invitation.EmployeeId == employee.Id
                    && invitation.ConsumedAt == null
                    && invitation.RevokedAt == null
                    && invitation.ExpiresAt > now)),

            // An outstanding link, none of them still live. Written as two conditions
            // rather than one because the rule is about the furthest-out link: somebody
            // holding a lapsed invitation and a fresh one is waiting on themselves.
            AccountStatus.InviteExpired => employees.Where(employee =>
                !dbContext.TenantMemberships.Any(membership =>
                    membership.EmployeeId == employee.Id
                    && membership.TenantId == employee.TenantId)
                && dbContext.EmployeeInvitations.Any(invitation =>
                    invitation.EmployeeId == employee.Id
                    && invitation.ConsumedAt == null
                    && invitation.RevokedAt == null)
                && !dbContext.EmployeeInvitations.Any(invitation =>
                    invitation.EmployeeId == employee.Id
                    && invitation.ConsumedAt == null
                    && invitation.RevokedAt == null
                    && invitation.ExpiresAt > now)),

            // Activated, and the default: an account attached here, whatever else is
            // outstanding. A live link beside a working account is an unused second
            // link, which is the same precedence AccountAccess.Status applies.
            _ => employees.Where(employee =>
                dbContext.TenantMemberships.Any(membership =>
                    membership.EmployeeId == employee.Id
                    && membership.TenantId == employee.TenantId)),
        };
    }

    // Everything except the status: the list defaults it, the stats count it.
    private IQueryable<Employee> Matching(EmployeeQuery query)
    {
        IQueryable<Employee> employees = Narrow(dbContext.Employees.AsNoTracking(), query);

        if (query.DepartmentId is Guid departmentId)
        {
            employees = employees.Where(employee => employee.DepartmentId == departmentId);
        }

        // Applied after Narrow, so a branch filter can only ever reduce what the viewer's
        // data scope already allows. Filtering before it would let somebody scoped to one
        // site ask about another.
        if (query.BranchId is Guid branchId)
        {
            employees = employees.Where(employee => employee.BranchId == branchId);
        }

        if (query.EmploymentType is EmploymentType employmentType)
        {
            employees = employees.Where(employee => employee.EmploymentType == employmentType);
        }

        if (query.WorkMode is WorkMode workMode)
        {
            employees = employees.Where(employee => employee.WorkMode == workMode);
        }

        // Someone with no start date recorded is outside any range, rather than
        // silently appearing in every one.
        if (query.StartedFrom is DateOnly from)
        {
            employees = employees.Where(employee =>
                employee.StartDate != null && employee.StartDate >= from);
        }

        if (query.StartedTo is DateOnly to)
        {
            employees = employees.Where(employee =>
                employee.StartDate != null && employee.StartDate <= to);
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            string pattern = $"%{EscapeLike(query.Search.Trim())}%";

            // Department is included because the search box offers it. It is a
            // separate table, so this becomes an EXISTS rather than a join — the
            // alternative is duplicating the name onto the employee row.
            employees = employees.Where(employee =>
                EF.Functions.ILike(employee.FirstName, pattern, @"\")
                || EF.Functions.ILike(employee.LastName, pattern, @"\")
                || EF.Functions.ILike(employee.Email, pattern, @"\")
                || dbContext.Departments.Any(department =>
                    department.Id == employee.DepartmentId
                    && EF.Functions.ILike(department.Name, pattern, @"\")));
        }

        return employees;
    }

    private IQueryable<EmployeeListItemDto> ProjectList(IQueryable<Employee> employees) =>
        employees
            .OrderBy(employee => employee.FirstName)
            .ThenBy(employee => employee.LastName)
            .Select(employee => new EmployeeListItemDto
            {
                Id = employee.Id,
                Name = employee.FirstName + " " + employee.LastName,
                Initials = employee.FirstName.Substring(0, 1) + employee.LastName.Substring(0, 1),
                AvatarFileId = employee.AvatarFileId,
                Email = employee.Email,
                Phone = employee.Phone,
                JobTitle = employee.JobTitle,
                DepartmentId = employee.DepartmentId,
                Department = dbContext.Departments
                    .Where(department => department.Id == employee.DepartmentId)
                    .Select(department => department.Name)
                    .FirstOrDefault(),
                BranchId = employee.BranchId,
                BranchName = dbContext.Branches
                    .Where(branch => branch.Id == employee.BranchId)
                    .Select(branch => branch.Name)
                    .FirstOrDefault(),
                DottedLineManagerId = employee.DottedLineManagerId,
                DottedLineManagerName = dbContext.Employees
                    .Where(other => other.Id == employee.DottedLineManagerId)
                    .Select(other => other.FirstName + " " + other.LastName)
                    .FirstOrDefault(),
                EmploymentType = employee.EmploymentType,
                WorkMode = employee.WorkMode,
                WorkLocation = employee.WorkLocation,
                Grade = employee.Grade,
                Gender = employee.Gender,
                Nationality = employee.Nationality,
                CountryOfEmployment = employee.CountryOfEmployment,
                State = employee.State,
                DateOfBirth = employee.DateOfBirth,
                Status = employee.Status,
                ManagerId = employee.ManagerId,
                ManagerName = dbContext.Employees
                    .Where(manager => manager.Id == employee.ManagerId)
                    .Select(manager => manager.FirstName + " " + manager.LastName)
                    .FirstOrDefault(),
                DirectReportCount = dbContext.Employees.Count(report => report.ManagerId == employee.Id),
                StartDate = employee.StartDate,
                EmployeeNumber = employee.EmployeeNumber,

                // The account side. Three subqueries rather than a join because each is
                // a different question about a different table and only one row of each
                // matters. AccountStatus itself is derived once the rows are in memory.
                //
                // Memberships are deliberately outside the tenant query filter — see the
                // comment on TenantMembership — so this says "here" by matching the
                // employee's own tenant. Matching the employee alone would in fact be
                // enough, since an employee record exists at one company only, but an
                // unqualified read of that table is the mistake its comment warns about,
                // and the next person should not have to work out why this one is safe.
                ActivatedAt = dbContext.TenantMemberships
                    .Where(membership => membership.EmployeeId == employee.Id
                        && membership.TenantId == employee.TenantId)
                    .Min(membership => (DateTimeOffset?)membership.CreatedAt),
                InvitedAt = dbContext.EmployeeInvitations
                    .Where(invitation => invitation.EmployeeId == employee.Id)
                    .Max(invitation => (DateTimeOffset?)invitation.CreatedAt),

                // The outstanding link. A resend revokes whatever came before it, so
                // there is at most one — but Max is what the rule means either way: the
                // furthest-out live link decides whether they are still waiting on
                // themselves or waiting on HR to send another.
                InviteExpiresAt = dbContext.EmployeeInvitations
                    .Where(invitation => invitation.EmployeeId == employee.Id
                        && invitation.ConsumedAt == null
                        && invitation.RevokedAt == null)
                    .Max(invitation => (DateTimeOffset?)invitation.ExpiresAt),
                RowVersion = EF.Property<uint>(employee, "xmin").ToString(),
            });

    // One copy of the rule, through EmployeeReach, which is the same subquery every
    // narrowed register uses. Deleted rows are reached as well: a status of Deleted is
    // not a query filter, so Restore and Delete both still find their record.
    public Task<bool> ReachesAsync(
        Guid id,
        Viewer viewer,
        CancellationToken cancellationToken = default) =>
        reach.ReachesAsync(viewer, id, cancellationToken);

    public async Task<EmployeeDto?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        EmployeeDto? employee = await Project(
                dbContext.Employees.AsNoTracking().Where(candidate => candidate.Id == id))
            .FirstOrDefaultAsync(cancellationToken);

        if (employee is not null)
        {
            employee = employee with
            {
                AccountStatus = AccountAccess.Status(
                    employee.ActivatedAt is not null,
                    employee.InviteExpiresAt,
                    timeProvider.GetUtcNow()),
            };
        }

        if (employee?.AvatarFileId is not Guid fileId)
        {
            return employee;
        }

        IReadOnlyDictionary<Guid, string> urls =
            await avatars.UrlsForAsync([fileId], cancellationToken);

        return urls.TryGetValue(fileId, out string? url) ? employee with { AvatarUrl = url } : employee;
    }

    // Whether each person can sign in, worked out from the facts the projection read.
    //
    // Applied here rather than in the query because "the link lapsed" is a comparison
    // against now, and because the rule belongs in the domain where the filter below and
    // any later caller can be held to the same answer. One reading of the clock for the
    // whole page, so a list cannot show two people on either side of the same second.
    private List<EmployeeListItemDto> WithAccountStatus(List<EmployeeListItemDto> items)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        return
        [
            .. items.Select(item => item with
            {
                AccountStatus = AccountAccess.Status(
                    item.ActivatedAt is not null, item.InviteExpiresAt, now),
            }),
        ];
    }

    private async Task<List<EmployeeListItemDto>> WithAvatarsAsync(
        List<EmployeeListItemDto> items,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<Guid, string> urls = await avatars.UrlsForAsync(
            items.Select(item => item.AvatarFileId), cancellationToken);

        if (urls.Count == 0)
        {
            return items;
        }

        return
        [
            .. items.Select(item => item.AvatarFileId is Guid id && urls.TryGetValue(id, out string? url)
                ? item with { AvatarUrl = url }
                : item),
        ];
    }

    // The one grouping field that is not a column on the row.
    //
    // A second query over the people actually being returned, rather than a collection
    // inside the projection: the projection already carries six correlated subqueries,
    // and joining a many-row side onto it multiplies all of them. Same shape as the
    // avatar pass above, and proportional to the answer either way.
    //
    // Not filtered on Skill.IsActive, to match the read on one person's skills. A
    // retired skill is still one they hold, and the two reads must not disagree about
    // whether they hold it.
    private async Task<List<EmployeeListItemDto>> WithSkillsAsync(
        List<EmployeeListItemDto> items,
        CancellationToken cancellationToken)
    {
        if (items.Count == 0)
        {
            return items;
        }

        HashSet<Guid> ids = [.. items.Select(item => item.Id)];

        var rows = await dbContext.EmployeeSkills
            .AsNoTracking()
            .Where(row => ids.Contains(row.EmployeeId))
            .Join(
                dbContext.Skills,
                row => row.SkillId,
                skill => skill.Id,
                (row, skill) => new { row.EmployeeId, skill.Name })
            .ToListAsync(cancellationToken);

        if (rows.Count == 0)
        {
            return items;
        }

        Dictionary<Guid, IReadOnlyList<string>> held = rows
            .GroupBy(row => row.EmployeeId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<string>)
                    [.. group.Select(row => row.Name).Distinct().Order(StringComparer.Ordinal)]);

        return
        [
            .. items.Select(item => held.TryGetValue(item.Id, out IReadOnlyList<string>? skills)
                ? item with { Skills = skills }
                : item),
        ];
    }

    // Asked by the routes somebody is entered through, rather than enforced in here —
    // see IEmployeeService.NeedsManagerAsync for why.
    public Task<bool> NeedsManagerAsync(CancellationToken cancellationToken = default) =>
        dbContext.Employees.AnyAsync(
            other => EmployeeLifecycle.InPost.Contains(other.Status), cancellationToken);

    public async Task<EmployeeResult> CreateAsync(
        EmployeeRequest request,
        OnboardingMethod via = OnboardingMethod.Manual,
        CancellationToken cancellationToken = default)
    {
        EmployeeOutcome? problem = await ValidateAsync(request, null, cancellationToken);

        if (problem is not null)
        {
            return EmployeeResult.Failed(problem.Value);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        Employee employee = new()
        {
            Id = Guid.NewGuid(),
            FirstName = request.FirstName.Trim(),
            LastName = request.LastName.Trim(),
            Email = request.Email.Trim(),
            CreatedAt = now,
            UpdatedAt = now,
        };

        Apply(employee, request);
        employee.OnboardingMethod = via;

        dbContext.Employees.Add(employee);

        // Added before the save, so the wizard's later steps land in the same
        // transaction as the person they describe. A record created without its bank
        // details because step 3 failed is worse than a rejected form.
        await ApplyBlocksAsync(employee, request, now, cancellationToken);

        // Kit is created in the assets module, staged into this same transaction so
        // the person and what they were handed commit together.
        if (request.Assets is { Count: > 0 } kit
            && await assets.StageForEmployeeAsync(employee.Id, kit, cancellationToken)
                is AssetOutcome assetProblem)
        {
            return EmployeeResult.Failed(assetProblem == AssetOutcome.DuplicateTag
                ? EmployeeOutcome.DuplicateAssetTag
                : EmployeeOutcome.NotFound);
        }

        // A new hire starts onboarding, whichever route they came in by. Somebody
        // recorded as already employed does not: a company migrating two hundred
        // long-serving staff was getting two hundred packs at PreBoarding, and a
        // checklist each once lifecycle events started runs.
        //
        // Staged into the same transaction for the same reason as the rest: an employee
        // saved without one would be invisible to the pipeline, and nothing would ever
        // go back and notice.
        bool onboards = OnboardingLifecycle.Starts(employee.Status);

        if (onboards)
        {
            await onboarding.EnsureAsync(employee.Id, cancellationToken);
        }

        // Somebody added after they already started is employed now, not tomorrow when
        // the daily job next runs. "I added them this morning and Motee says they do not
        // work here" is the report that follows otherwise.
        //
        // After the onboarding decision above, deliberately. A hire whose start date has
        // passed still gets their pack — they are onboarding and employed at the same
        // time, which is the normal state of a first week. Reading the status after this
        // moved it would instead decide they were never joining.
        if (await day.StatusForAsync(
                employee.Status,
                employee.StartDate,
                employee.EmploymentType,
                cancellationToken)
            is EmployeeStatus started)
        {
            employee.Status = started;
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        // And the work that onboarding them means, from the company's onboarding
        // workflow. After the save, because a run cannot be started against a record
        // that is not committed — and because the hire stands whatever the checklist
        // does: a company that has archived its onboarding workflow still gets to hire
        // people, and the record carries the reason there are no tasks.
        if (onboards)
        {
            await onboarding.StartTasksAsync(employee.Id, cancellationToken);
        }

        await LinkExistingUserAsync(employee, cancellationToken);

        // The branch they were hired into, as the first entry in their posting history.
        // Does nothing when the company has no branches set up, which is why the result
        // is not checked: a hire does not fail over a site record.
        await branchMoves.RecordInitialAsync(employee.Id, cancellationToken);

        // The opening figure, where HR typed one in. After the save, because the pay
        // row has a foreign key to the employee — and the hire stands whatever happens
        // here, which is why the result is not checked: a refused salary must not
        // unmake a person who has already been onboarded and sent their pack.
        if (request.StartingSalary is decimal opening)
        {
            await compensation.RecordStartingAsync(
                employee.Id,
                opening,
                request.Currency,
                request.SalaryPeriod,

                // Their own start date unless the caller says the salary began later.
                // Only the import does, and only for staff who already worked here.
                request.SalaryEffectiveDate
                    ?? employee.StartDate
                    ?? DateOnly.FromDateTime(now.UtcDateTime),
                cancellationToken);
        }

        return EmployeeResult.Ok((await GetAsync(employee.Id, cancellationToken))!);
    }

    // Links an account that already exists to the employee record created for it.
    //
    // The owner is excluded, and used to be the whole reason this existed: they sign up
    // before any employee does, so creating their own record was how they acquired one.
    // They no longer may — an owner runs the account rather than working there, so they
    // do not appear in the directory, take no leave and sit in nobody's reporting line.
    // The database refuses the pairing outright; skipping them here is what turns that
    // into "the record was created, unlinked" instead of a constraint violation.
    //
    // The other direction is the invite flow, which creates the account from the employee
    // and links it at that point.
    private async Task LinkExistingUserAsync(Employee employee, CancellationToken cancellationToken)
    {
        string email = employee.Email;

        // Matched through the membership, not the account.
        //
        // The question is "is there an account that already belongs to this company and
        // is not yet anybody's employee record", and the membership is the only thing
        // that can answer it now. Asking the account instead — users.tenant_id, as this
        // did — asks which company the address *registered* with, which is a different
        // question with a coincidentally similar answer while nobody worked at two.
        //
        // The distinction is the whole safeguard here. An address on Motee at another
        // company must not be linked by typing it into this company's employee form:
        // that would attach somebody else's account, with access to this company's
        // data, without their ever agreeing. They join through the invitation, which
        // reaches their mailbox and asks for their password.
        //
        // Owners are excluded by the is_owner clause for the reason above: an owner
        // runs the company rather than working there, and the database refuses the
        // pairing anyway.
        TenantMembership? membership = await dbContext.TenantMemberships
            .FirstOrDefaultAsync(
                candidate => candidate.TenantId == employee.TenantId
                    && candidate.EmployeeId == null
                    && !candidate.IsOwner
                    && dbContext.Users.Any(user => user.Id == candidate.UserId
                        && user.NormalizedEmail == email.ToUpperInvariant()),
                cancellationToken);

        if (membership is null)
        {
            return;
        }

        membership.EmployeeId = employee.Id;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<EmployeeResult> UpdateAsync(
        Guid id,
        EmployeeRequest request,
        CancellationToken cancellationToken = default)
    {
        Employee? employee = await dbContext.Employees
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (employee is null)
        {
            return EmployeeResult.Failed(EmployeeOutcome.NotFound);
        }

        // Before the validation, so a stale form is told it is stale rather than told
        // about a clash with a value somebody else has already changed.
        if (RowVersions.Stale(request.RowVersion, RowVersions.Of(dbContext, employee)))
        {
            return EmployeeResult.Failed(EmployeeOutcome.StaleVersion);
        }

        EmployeeOutcome? problem = await ValidateAsync(request, id, cancellationToken);

        if (problem is not null)
        {
            return EmployeeResult.Failed(problem.Value);
        }

        // Saving the form must not be a back door around the lifecycle rules.
        if (!EmployeeLifecycle.CanMove(employee.Status, request.Status))
        {
            return EmployeeResult.Failed(EmployeeOutcome.InvalidStatusChange);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        Apply(employee, request);
        employee.UpdatedAt = now;

        // The same rule as on create: a start date corrected to a date already past
        // means they have started, and should not have to wait for the overnight job.
        // Read after Apply, so it sees the date being saved rather than the old one.
        if (await day.StatusForAsync(
                employee.Status,
                employee.StartDate,
                employee.EmploymentType,
                cancellationToken)
            is EmployeeStatus started)
        {
            employee.Status = started;
        }

        await ApplyBlocksAsync(employee, request, now, cancellationToken);

        await dbContext.SaveChangesAsync(cancellationToken);

        return EmployeeResult.Ok((await GetAsync(id, cancellationToken))!);
    }

    public async Task<EmployeeResult> ChangeStatusAsync(
        Guid id,
        EmployeeStatus status,
        CancellationToken cancellationToken = default)
    {
        Employee? employee = await dbContext.Employees
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (employee is null)
        {
            return EmployeeResult.Failed(EmployeeOutcome.NotFound);
        }

        if (!EmployeeLifecycle.CanMove(employee.Status, status))
        {
            return EmployeeResult.Failed(EmployeeOutcome.InvalidStatusChange);
        }

        // Leaving the bin is measured from where they were when they went in, so the bin
        // is not a way around the lifecycle. Deleting a leaver and restoring them was a
        // rehire in two clicks — Inactive reaches nothing, but Deleted reaches Active —
        // and it reopened their account on the way through.
        //
        // Only applies where we know what they were. Records deleted before that was
        // recorded keep the old permissive behaviour, because the alternative is guessing
        // at history and stranding records nobody can restore.
        if (employee.Status == EmployeeStatus.Deleted
            && status != EmployeeStatus.Deleted
            && employee.StatusBeforeDeletion is EmployeeStatus was
            && !EmployeeLifecycle.CanMove(was, status))
        {
            return EmployeeResult.Failed(EmployeeOutcome.InvalidStatusChange);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        // Leaving is the point at which the date is known, so it is recorded here
        // rather than left for someone to fill in later.
        if (status == EmployeeStatus.Inactive && employee.DateOfLeaving is null)
        {
            employee.DateOfLeaving = DateOnly.FromDateTime(now.UtcDateTime);
        }

        // What to put them back as, written on the way in and spent on the way out.
        // Deleted to Deleted is excluded or the second delete would record the bin
        // itself as the status to restore.
        if (status == EmployeeStatus.Deleted && employee.Status != EmployeeStatus.Deleted)
        {
            employee.StatusBeforeDeletion = employee.Status;
        }
        else if (employee.Status == EmployeeStatus.Deleted)
        {
            employee.StatusBeforeDeletion = null;
        }

        employee.Status = status;
        employee.UpdatedAt = now;

        // The account follows the employment.
        //
        // Nothing in the authentication path reads this row, so without these two calls
        // marking somebody Deleted changed HR's record of them and left their password
        // working. Both ends matter: somebody taken back on and still locked out has no
        // way to tell why, and no screen that explains it.
        //
        // Before the save, so the employee row and the door it controls land together.
        //
        // The reopen is narrow by design and the width is AccountDoor's to enforce: this
        // runs on any move to Active, including a form saved with the status untouched,
        // so it must not be able to lift an administrator's lock or revocation. See
        // ReopenAsync, which only undoes a door employment shut.
        if (status is EmployeeStatus.Deleted or EmployeeStatus.Inactive)
        {
            await accounts.CloseAsync(
                id,
                status == EmployeeStatus.Deleted
                    ? "Employee record deleted."
                    : "No longer employed here.",
                cancellationToken);
        }
        // Every status that means they belong here, not Active alone. Restore puts
        // somebody back as whatever they were, and a probationer deleted and restored
        // would otherwise come back on the system with their password still dead.
        //
        // Offboarding is left out. Access is revoked by hand during an exit, deliberately
        // and while the record sits in exactly that status, so reopening on it would mean
        // any save of the employee form handed the leaver their access back.
        else if (status is not EmployeeStatus.Offboarding)
        {
            await accounts.ReopenAsync(id, cancellationToken);
        }

        await dbContext.SaveChangesAsync(cancellationToken);

        // Anything waiting on them is now waiting on nobody. Same reasoning as the exit
        // path, and the same ordering — whether somebody can still act is read from the
        // membership in the database, so the close above has to be committed first.
        //
        // Deleting and deactivating both count: an exit is the usual way somebody stops
        // being able to act, but it is not the only one, and a chain stranded by a
        // deletion is stranded exactly as hard.
        if (status is EmployeeStatus.Deleted or EmployeeStatus.Inactive)
        {
            await approvals.ReresolveAroundAsync(id, cancellationToken);
        }

        return EmployeeResult.Ok((await GetAsync(id, cancellationToken))!);
    }

    // Out of the bin and back to whatever they were, which is the whole point of it
    // taking no status: the caller does not get to decide, because the Restore button is
    // one button for every row and the right answer differs per row. A leaver comes back
    // a leaver with their account still shut; somebody on probation comes back on
    // probation with their password working again.
    public async Task<EmployeeResult> RestoreAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        Employee? employee = await dbContext.Employees
            .AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (employee is null)
        {
            return EmployeeResult.Failed(EmployeeOutcome.NotFound);
        }

        // Refused rather than treated as nothing to do. "Restore" against a record that
        // is not deleted means the screen and the database disagree about which tab this
        // row is on, and answering it with a cheerful 200 hides that.
        if (employee.Status != EmployeeStatus.Deleted)
        {
            return EmployeeResult.Failed(EmployeeOutcome.NotDeleted);
        }

        return await ChangeStatusAsync(
            id, employee.StatusBeforeDeletion ?? EmployeeStatus.Pending, cancellationToken);
    }

    public async Task<EmployeeResult> SetAvatarAsync(
        Guid id,
        Guid fileId,
        CancellationToken cancellationToken = default)
    {
        Employee? employee = await dbContext.Employees
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (employee is null)
        {
            return EmployeeResult.Failed(EmployeeOutcome.NotFound);
        }

        // Read through the tenant filter, so another company's file is indistinguishable
        // from one that does not exist.
        FilePurpose? purpose = await dbContext.StoredFiles
            .AsNoTracking()
            .Where(file => file.Id == fileId)
            .Select(file => (FilePurpose?)file.Purpose)
            .FirstOrDefaultAsync(cancellationToken);

        if (purpose is null)
        {
            return EmployeeResult.Failed(EmployeeOutcome.PhotoFileNotFound);
        }

        if (purpose != FilePurpose.EmployeeAvatar)
        {
            return EmployeeResult.Failed(EmployeeOutcome.NotAPhoto);
        }

        // Not narrowed to files whose owner is this employee. HR uploads and assigns in
        // two calls and the owner on the upload is whatever the client sent, so requiring
        // it would refuse a legitimate save over a field nothing validates. Everything
        // reachable here is already a photo inside this company, which is a picture the
        // person doing this can see anyway.
        employee.AvatarFileId = fileId;
        employee.UpdatedAt = timeProvider.GetUtcNow();

        // No audit call here: this register is audited by the save-changes interceptor,
        // which sees the column change on its own. Recording it twice would put two
        // entries behind one act.
        await dbContext.SaveChangesAsync(cancellationToken);

        return EmployeeResult.Ok((await GetAsync(id, cancellationToken))!);
    }

    public async Task<EmployeeResult> RemoveAvatarAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        Employee? employee = await dbContext.Employees
            .FirstOrDefaultAsync(candidate => candidate.Id == id, cancellationToken);

        if (employee is null)
        {
            return EmployeeResult.Failed(EmployeeOutcome.NotFound);
        }

        // Nothing to clear is a success, but not worth an audit entry.
        if (employee.AvatarFileId is not null)
        {
            employee.AvatarFileId = null;
            employee.UpdatedAt = timeProvider.GetUtcNow();

            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return EmployeeResult.Ok((await GetAsync(id, cancellationToken))!);
    }

    // A Line Manager who can edit employees must not thereby be able to edit the
    // whole company. Scope decides which rows they reach at all.
    //
    // The rule itself lives in EmployeeReach, which every other register now narrows
    // with too. It used to live here, as the only register that narrowed at all — and
    // keeping a second copy would mean the employee list and the contract register
    // could come to disagree about who a department-scoped user may see.
    private IQueryable<Employee> Narrow(IQueryable<Employee> employees, EmployeeQuery query)
    {
        if (query.Scope.Kind == DataScopeKind.All)
        {
            return employees;
        }

        IQueryable<Guid> reachable = reach.IdsOf(
            Viewer.Of(query.Scope, query.ViewerEmployeeId));

        return employees.Where(employee => reachable.Contains(employee.Id));
    }

    private async Task<EmployeeOutcome?> ValidateAsync(
        EmployeeRequest request,
        Guid? excludingId,
        CancellationToken cancellationToken)
    {
        IQueryable<Employee> others = dbContext.Employees
            .Where(employee => employee.Id != excludingId);

        string email = request.Email.Trim();

        if (await others.AnyAsync(
                employee => EF.Functions.ILike(employee.Email, EscapeLike(email), @"\"),
                cancellationToken))
        {
            return EmployeeOutcome.DuplicateEmail;
        }

        string? number = Trimmed(request.EmployeeNumber);

        if (number is not null
            && await others.AnyAsync(employee => employee.EmployeeNumber == number, cancellationToken))
        {
            return EmployeeOutcome.DuplicateEmployeeNumber;
        }

        // The tenant filter makes this a tenant check too: a department from another
        // company simply is not visible here.
        if (!await dbContext.Departments.AnyAsync(
                department => department.Id == request.DepartmentId, cancellationToken))
        {
            return EmployeeOutcome.UnknownDepartment;
        }

        if (request.ManagerId is Guid managerId)
        {
            if (managerId == excludingId)
            {
                return EmployeeOutcome.ManagerCycle;
            }

            if (!await dbContext.Employees.AnyAsync(
                    manager => manager.Id == managerId, cancellationToken))
            {
                return EmployeeOutcome.UnknownManager;
            }

            if (excludingId is Guid employeeId
                && await ReportsToAsync(managerId, employeeId, cancellationToken))
            {
                return EmployeeOutcome.ManagerCycle;
            }
        }

        if (request.DottedLineManagerId is Guid dottedId)
        {
            // Refused for any structure but matrix. Ignoring it instead would leave an HR
            // admin believing they recorded a project manager, with nothing to show they
            // had not — and the setting that permits it would stay decorative.
            if (!StructureTypes.AllowsSecondaryReporting(await StructureAsync(cancellationToken)))
            {
                return EmployeeOutcome.SecondaryReportingNotAllowed;
            }

            // Somebody cannot be their own project manager. No cycle walk beyond that:
            // dotted lines are not a hierarchy — nothing recurses through them — so a
            // loop between two of them is unusual data, not a hang.
            if (dottedId == excludingId
                || !await dbContext.Employees.AnyAsync(
                    candidate => candidate.Id == dottedId, cancellationToken))
            {
                return EmployeeOutcome.UnknownDottedLineManager;
            }
        }

        return null;
    }

    private async Task<StructureType> StructureAsync(CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return StructureType.Hierarchical;
        }

        TenantSettings? settings = await dbContext.Tenants
            .AsNoTracking()
            .Where(tenant => tenant.Id == tenantId)
            .Select(tenant => tenant.Settings)
            .FirstOrDefaultAsync(cancellationToken);

        return settings?.StructureType ?? StructureType.Hierarchical;
    }

    // Walks up from the proposed manager. If the employee appears, pointing one at
    // the other would close a loop and every hierarchy walk after it would not
    // terminate.
    private async Task<bool> ReportsToAsync(
        Guid managerId,
        Guid employeeId,
        CancellationToken cancellationToken)
    {
        Guid? current = managerId;
        HashSet<Guid> seen = [];

        while (current is Guid id && seen.Add(id))
        {
            if (id == employeeId)
            {
                return true;
            }

            current = await dbContext.Employees
                .Where(employee => employee.Id == id)
                .Select(employee => employee.ManagerId)
                .FirstOrDefaultAsync(cancellationToken);
        }

        return false;
    }

    // Each block is upserted only when the request carries it. An absent block means
    // "this request is not about that step" — on update, a form that never opened the
    // Bank Details tab must not wipe what is already there.
    private async Task ApplyBlocksAsync(
        Employee employee,
        SelfProfileRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (request.BankDetails is BankDetailsRequest bank)
        {
            EmployeeBankDetails row = await dbContext.EmployeeBankDetails
                .FirstOrDefaultAsync(
                    candidate => candidate.EmployeeId == employee.Id, cancellationToken)
                ?? Add(new EmployeeBankDetails { Id = Guid.NewGuid(), EmployeeId = employee.Id });

            row.BankName = Trimmed(bank.BankName);
            row.AccountNumber = Trimmed(bank.AccountNumber);
            row.SortCode = Trimmed(bank.SortCode);
            row.AccountHolderName = Trimmed(bank.AccountHolderName);
            row.UpdatedAt = now;
        }

        if (request.IdentityDocuments is IdentityDocumentsRequest documents)
        {
            EmployeeIdentityDocuments row = await dbContext.EmployeeIdentityDocuments
                .FirstOrDefaultAsync(
                    candidate => candidate.EmployeeId == employee.Id, cancellationToken)
                ?? Add(new EmployeeIdentityDocuments
                {
                    Id = Guid.NewGuid(),
                    EmployeeId = employee.Id,
                });

            row.NationalIdNumber = Trimmed(documents.NationalIdNumber);
            row.TaxIdNumber = Trimmed(documents.TaxIdNumber);
            row.PensionId = Trimmed(documents.PensionId);
            row.HousingFundNumber = Trimmed(documents.HousingFundNumber);
            row.DrivingLicenceNumber = Trimmed(documents.DrivingLicenceNumber);
            row.DrivingLicenceExpiry = documents.DrivingLicenceExpiry;
            row.PassportNumber = Trimmed(documents.PassportNumber);
            row.PassportExpiry = documents.PassportExpiry;
            row.PassportIssuingCountry = Trimmed(documents.PassportIssuingCountry);
            row.UpdatedAt = now;
        }

        if (request.Medical is MedicalRequest medical)
        {
            EmployeeMedical row = await dbContext.EmployeeMedical
                .FirstOrDefaultAsync(
                    candidate => candidate.EmployeeId == employee.Id, cancellationToken)
                ?? Add(new EmployeeMedical { Id = Guid.NewGuid(), EmployeeId = employee.Id });

            row.Allergies = Trimmed(medical.Allergies);
            row.Conditions = Trimmed(medical.Conditions);
            row.Medications = Trimmed(medical.Medications);
            row.DietaryRequirements = Trimmed(medical.DietaryRequirements);
            row.AccessibilityNeeds = Trimmed(medical.AccessibilityNeeds);
            row.DoctorName = Trimmed(medical.DoctorName);
            row.DoctorPhone = Trimmed(medical.DoctorPhone);
            row.DoctorPractice = Trimmed(medical.DoctorPractice);
            row.UpdatedAt = now;
        }

        // TenantId is stamped by SaveChanges, so it is not set here.
        TEntity Add<TEntity>(TEntity row) where TEntity : class
        {
            dbContext.Set<TEntity>().Add(row);
            return row;
        }
    }

    // Recorded here rather than through an endpoint the client calls after rendering.
    // A "I have just looked at this" route is only ever as honest as the client, and
    // the screens stopped calling it at all - which is how HR came to be told views
    // were logged when none were. The read is the view.
    //
    // Only the medical block. Every other part of a profile is ordinary HR work, and
    // logging each open would bury the entries that matter under the ones that do not.
    public async Task<MedicalDto?> GetMedicalAsync(
        Guid employeeId,
        CancellationToken cancellationToken = default)
    {
        MedicalDto? medical = await MedicalRowAsync(employeeId, cancellationToken);

        if (medical is null)
        {
            return null;
        }

        // employee.medical, not organization.employees. The module decides which
        // permission a trail entry is read under, and "HR opened Ada's health record"
        // belongs behind the same grant as the record itself - filing it under the
        // employees module would show it to everybody who can read the audit trail.
        //
        // The employee's id rather than the medical row's: whose record it was is the
        // fact, and the row id means nothing to anybody reading the trail.
        audit.Record(
            AuditAction.View,
            "employee.medical",
            "Medical record opened",
            entityId: employeeId,
            entityType: nameof(EmployeeMedical));

        // Saved here because this is a read: nothing else in this request commits, so
        // the entry the interceptor would otherwise carry has no write to ride along
        // with. Failing to record the view must not fail the read, so the save is not
        // allowed to throw past here.
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The trail lost a row. Returning a 500 for the record itself would be the
            // worse trade, and the application log already carries the failure.
        }

        return medical;
    }

    private async Task<MedicalDto?> MedicalRowAsync(
        Guid employeeId,
        CancellationToken cancellationToken) =>
        await dbContext.EmployeeMedical
            .AsNoTracking()
            .Where(medical => medical.EmployeeId == employeeId)
            .Select(medical => new MedicalDto
            {
                Allergies = medical.Allergies,
                Conditions = medical.Conditions,
                Medications = medical.Medications,
                DietaryRequirements = medical.DietaryRequirements,
                AccessibilityNeeds = medical.AccessibilityNeeds,
                DoctorName = medical.DoctorName,
                DoctorPhone = medical.DoctorPhone,
                DoctorPractice = medical.DoctorPractice,

                // The employee's version, not this row's: the medical block is saved
                // through the employee form, so that is the token the save checks.
                RowVersion = dbContext.Employees
                    .Where(employee => employee.Id == medical.EmployeeId)
                    .Select(employee => EF.Property<uint>(employee, "xmin").ToString())
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(cancellationToken);

    public async Task StageSelfProfileAsync(
        Guid employeeId,
        SelfProfileRequest profile,
        CancellationToken cancellationToken = default)
    {
        Employee? employee = await dbContext.Employees
            .FirstOrDefaultAsync(candidate => candidate.Id == employeeId, cancellationToken);

        if (employee is null)
        {
            return;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        // Only the self-owned half. Nothing here can touch department, job title,
        // employment type, manager, start date, status or assigned kit.
        ApplySelf(employee, profile);
        employee.UpdatedAt = now;

        await ApplyBlocksAsync(employee, profile, now, cancellationToken);
    }

    // The half of the form the person owns, shared by the manual wizard and
    // self-onboarding so the two cannot drift apart.
    private static void ApplySelf(Employee employee, SelfProfileRequest request)
    {
        employee.Title = Trimmed(request.Title);
        employee.PreferredName = Trimmed(request.PreferredName);
        employee.MaidenName = Trimmed(request.MaidenName);
        employee.Initials = Trimmed(request.Initials);
        employee.Phone = Trimmed(request.Phone);
        employee.PersonalEmail = Trimmed(request.PersonalEmail);
        employee.DateOfBirth = request.DateOfBirth;
        employee.Gender = Genders.Canonical(request.Gender);
        employee.Nationality = Trimmed(request.Nationality);
        employee.Ethnicity = Trimmed(request.Ethnicity);
        employee.MaritalStatus = Trimmed(request.MaritalStatus);
        employee.Address = Trimmed(request.Address);
        employee.State = Trimmed(request.State);
        employee.CountryOfEmployment = Trimmed(request.CountryOfEmployment);
        employee.EmergencyContactName = Trimmed(request.EmergencyContactName);
        employee.EmergencyContactRelationship = Trimmed(request.EmergencyContactRelationship);
        employee.EmergencyContactPhone = Trimmed(request.EmergencyContactPhone);
        employee.EmergencyContactEmail = Trimmed(request.EmergencyContactEmail);
    }

    private static void Apply(Employee employee, EmployeeRequest request)
    {
        ApplySelf(employee, request);

        employee.FirstName = request.FirstName.Trim();
        employee.MiddleName = Trimmed(request.MiddleName);
        employee.LastName = request.LastName.Trim();
        employee.Email = request.Email.Trim();
        employee.EmployeeNumber = Trimmed(request.EmployeeNumber);
        employee.JobTitle = Trimmed(request.JobTitle);
        employee.DepartmentId = request.DepartmentId;
        employee.BranchId = request.BranchId;
        employee.DottedLineManagerId = request.DottedLineManagerId;
        employee.EmploymentType = request.EmploymentType;
        employee.ManagerId = request.ManagerId;
        employee.StartDate = request.StartDate;
        employee.WorkLocation = Trimmed(request.WorkLocation);
        employee.WorkMode = request.WorkMode;
        employee.Grade = Trimmed(request.Grade);
        employee.Status = request.Status;
    }

    private IQueryable<EmployeeDto> Project(IQueryable<Employee> query) =>
        query.Select(employee => new EmployeeDto
        {
            Id = employee.Id,
            Title = employee.Title,
            FirstName = employee.FirstName,
            MiddleName = employee.MiddleName,
            LastName = employee.LastName,
            FullName = employee.MiddleName == null
                ? employee.FirstName + " " + employee.LastName
                : employee.FirstName + " " + employee.MiddleName + " " + employee.LastName,
            PreferredName = employee.PreferredName,
            MaidenName = employee.MaidenName,
            Initials = employee.Initials,
            AvatarFileId = employee.AvatarFileId,
            Email = employee.Email,
            Phone = employee.Phone,
            PersonalEmail = employee.PersonalEmail,

            // The contract in force, newest first where an old one was never terminated.
            // A correlated read rather than a column on the employee, so HR changes it in
            // one place and there is nothing to keep in step.
            NoticePeriodDays = dbContext.Contracts
                .Where(contract => contract.EmployeeId == employee.Id
                    && contract.Status == ContractStatus.Active
                    && !contract.IsArchived)
                .OrderByDescending(contract => contract.StartDate)
                .Select(contract => (int?)contract.NoticePeriodDays)
                .FirstOrDefault(),

            DateOfBirth = employee.DateOfBirth,
            Gender = employee.Gender,
            Nationality = employee.Nationality,
            Ethnicity = employee.Ethnicity,
            MaritalStatus = employee.MaritalStatus,
            Address = employee.Address,
            State = employee.State,
            CountryOfEmployment = employee.CountryOfEmployment,
            EmployeeNumber = employee.EmployeeNumber,
            JobTitle = employee.JobTitle,
            DepartmentId = employee.DepartmentId,
            Department = dbContext.Departments
                .Where(department => department.Id == employee.DepartmentId)
                .Select(department => department.Name)
                .FirstOrDefault(),
            BranchId = employee.BranchId,
            BranchName = dbContext.Branches
                .Where(branch => branch.Id == employee.BranchId)
                .Select(branch => branch.Name)
                .FirstOrDefault(),
            DottedLineManagerId = employee.DottedLineManagerId,
            DottedLineManagerName = dbContext.Employees
                .Where(other => other.Id == employee.DottedLineManagerId)
                .Select(other => other.FirstName + " " + other.LastName)
                .FirstOrDefault(),
            EmploymentType = employee.EmploymentType,
            ManagerId = employee.ManagerId,
            ManagerName = dbContext.Employees
                .Where(manager => manager.Id == employee.ManagerId)
                .Select(manager => manager.FirstName + " " + manager.LastName)
                .FirstOrDefault(),
            DirectReportCount = dbContext.Employees.Count(report => report.ManagerId == employee.Id),
            Status = employee.Status,
            StartDate = employee.StartDate,
            WorkLocation = employee.WorkLocation,
            WorkMode = employee.WorkMode,
            Grade = employee.Grade,
            EmergencyContactName = employee.EmergencyContactName,
            EmergencyContactRelationship = employee.EmergencyContactRelationship,
            EmergencyContactPhone = employee.EmergencyContactPhone,
            EmergencyContactEmail = employee.EmergencyContactEmail,
            BankDetails = dbContext.EmployeeBankDetails
                .Where(details => details.EmployeeId == employee.Id)
                .Select(details => new BankDetailsDto
                {
                    BankName = details.BankName,
                    AccountNumber = details.AccountNumber,
                    SortCode = details.SortCode,
                    AccountHolderName = details.AccountHolderName,
                })
                .FirstOrDefault(),
            IdentityDocuments = dbContext.EmployeeIdentityDocuments
                .Where(documents => documents.EmployeeId == employee.Id)
                .Select(documents => new IdentityDocumentsDto
                {
                    NationalIdNumber = documents.NationalIdNumber,
                    TaxIdNumber = documents.TaxIdNumber,
                    PensionId = documents.PensionId,
                    HousingFundNumber = documents.HousingFundNumber,
                    DrivingLicenceNumber = documents.DrivingLicenceNumber,
                    DrivingLicenceExpiry = documents.DrivingLicenceExpiry,
                    PassportNumber = documents.PassportNumber,
                    PassportExpiry = documents.PassportExpiry,
                    PassportIssuingCountry = documents.PassportIssuingCountry,
                })
                .FirstOrDefault(),
            OnboardingMethod = employee.OnboardingMethod,

            // The same three facts the list carries, asked the same way. See the
            // comments there.
            ActivatedAt = dbContext.TenantMemberships
                .Where(membership => membership.EmployeeId == employee.Id
                    && membership.TenantId == employee.TenantId)
                .Min(membership => (DateTimeOffset?)membership.CreatedAt),
            InvitedAt = dbContext.EmployeeInvitations
                .Where(invitation => invitation.EmployeeId == employee.Id)
                .Max(invitation => (DateTimeOffset?)invitation.CreatedAt),
            InviteExpiresAt = dbContext.EmployeeInvitations
                .Where(invitation => invitation.EmployeeId == employee.Id
                    && invitation.ConsumedAt == null
                    && invitation.RevokedAt == null)
                .Max(invitation => (DateTimeOffset?)invitation.ExpiresAt),
            CreatedAt = employee.CreatedAt,
            UpdatedAt = employee.UpdatedAt,
            RowVersion = EF.Property<uint>(employee, "xmin").ToString(),
        });

    private static string EscapeLike(string value) => value
        .Replace(@"\", @"\\", StringComparison.Ordinal)
        .Replace("%", @"\%", StringComparison.Ordinal)
        .Replace("_", @"\_", StringComparison.Ordinal);

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
