using System.Globalization;
using System.Text;
using Asp.Versioning;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Api.Contracts.Employees;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Documents;
using Motee.Application.Employees;
using Motee.Application.Exports;
using Motee.Application.Onboarding;
using Motee.Application.Work;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;

namespace Motee.Api.Controllers;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/employees")]
public class EmployeesController(
    IEmployeeService employees,
    IJoinerPackService joinerPacks,
    IWorkforceDataQualityService dataQuality,
    IUserPermissions userPermissions,
    IValidator<EmployeeRequest> validator) : ApiControllerBase
{
    private const string Module = "organization.employees";

    private const string MedicalModule = "employee.medical";

    // Whether this caller's grant reaches the employee named in the URL.
    //
    // [RequiresPermission] says they may edit *an* employee; it does not say which one,
    // and every write by id here used to stop at that. A Line Manager granted Edit over
    // their direct reports could change anybody's job title, department, manager, photo
    // or status, delete the record or restore it, by putting the id in the URL.
    //
    // Asked of the register rather than built from the list the caller may see, because
    // Restore only ever names a deleted row and a list of the living would refuse the
    // one row it exists for.
    private Task<bool> ReachesAsync(Guid id, CancellationToken cancellationToken) =>
        employees.ReachesAsync(id, Caller(), cancellationToken);

    // Not found rather than forbidden, the same answer the narrowed reads give: telling
    // somebody a record exists but is not theirs is itself a disclosure.
    private IActionResult NotReachable<T>() =>
        Failure<T>(MoteeStatusCodes.NotFound, "Employee not found.");

    // Their own record, on a write, without the reach that would make it HR's business.
    //
    // EmployeeReach counts somebody as one of their own direct reports — right for the
    // list a manager works from, wrong for every write that reuses it. A Line Manager
    // could promote themselves by putting their own id in the URL, and it was never only
    // managers: SelfServicePolicy grants this module Edit at Self scope to every
    // signed-in employee, and Self reaches self.
    //
    // The rule is company-wide reach rather than "not a manager", because HR edits
    // everybody and themselves with them — a company whose only owner could not correct
    // their own start date would be worse off than before this check.
    //
    // The asking path already exists: a profile change request against the same field,
    // which applies when somebody approves it. This closes the back door past it.
    private bool TheirOwnRecord(Guid id) =>
        ViewerEmployeeId() == id && GrantedScope().Kind < DataScopeKind.All;

    // Forbidden rather than the 404 the reach refusals give. There is nothing to conceal
    // from somebody about their own record, and the useful answer is which door to use.
    private IActionResult NotYourOwn<T>() =>
        Failure<T>(
            MoteeStatusCodes.Forbidden,
            "You cannot change your own record here. Request the change and somebody "
            + "with company-wide access approves it.");

    // Both checks every write by id makes, in one place: null when the caller may go
    // ahead, the refusal to return otherwise.
    //
    // Together rather than two calls at each site, because the fault this closes was one
    // of the two being missing. A write added later gets both or neither.
    private async Task<IActionResult?> RefusedWriteAsync<T>(
        Guid id,
        CancellationToken cancellationToken)
    {
        if (!await ReachesAsync(id, cancellationToken))
        {
            return NotReachable<T>();
        }

        return TheirOwnRecord(id) ? NotYourOwn<T>() : null;
    }

    private const string PayModule = "employee.pay";

    // The filing module, not this one: what is on somebody's file is a documents
    // question asked from a profile, and whoever cannot see filing at all should not
    // reach it by way of an employee id.
    private const string DocumentsModule = "operations.documents";

    private const string MedicalDenied =
        "You do not have permission to record medical details for an employee.";

    private const string PayDenied =
        "You do not have permission to record what an employee is paid.";

    // A guard against a runaway upload, not a business limit. Each row is a separate
    // round trip, so a very large file would hold the request open for minutes.
    private const int MaxImportRows = 1_000;

    [HttpGet]
    [ProducesResponseType<PagedResult<EmployeeListItemDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> List(
        [FromQuery] EmployeeFilters filters,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = PagedQuery.DefaultPageSize,
        CancellationToken cancellationToken = default) =>
        Ok(await employees.ListAsync(
            Query(filters) with { Page = page, PageSize = pageSize },
            cancellationToken));

    // The staff directory, open to everybody signed in.
    //
    // /employees above is the register, and it is narrowed by the caller's scope —
    // which for an ordinary employee is Self, so it returns them and nobody else. That
    // is the right answer for a file holding salaries, statuses and account state, and
    // the wrong one for "who is our finance lead?" or "who can cover this approval?".
    //
    // So rather than widening organization.employees, this is a second, much narrower
    // door: pass-level fields only, everybody in post, no salary, no phone, no status.
    // The precedent is already here — /company/org-chart shows the whole reporting line
    // to every employee, and search returns colleagues' names and job titles — and this
    // route carries no more than either of them.
    [HttpGet("directory")]
    [ProducesResponseType<PagedResult<DirectoryEntryDto>>(StatusCodes.Status200OK)]
    [RequiresEmployee]
    public async Task<IActionResult> Directory(
        [FromQuery] string? search = null,
        [FromQuery] Guid? departmentId = null,
        [FromQuery] Guid? branchId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = PagedQuery.DefaultPageSize,
        CancellationToken cancellationToken = default) =>
        Ok(await employees.DirectoryAsync(
            new DirectoryQuery
            {
                Search = search,
                DepartmentId = departmentId,
                BranchId = branchId,
                Page = page,
                PageSize = pageSize,
            },
            cancellationToken));

    // The stat cards and the tab counts. Same filters as the list, minus the status
    // it is counting, so a card and the rows it drills into show the same number.
    // Headcount figures for the whole company, so more than your own records — an
    // employee's own dashboard is /dashboard/mine. Gated rather than narrowed, like the
    // other aggregates.
    [HttpGet("stats")]
    [ProducesResponseType<EmployeeStatsDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> Stats(
        [FromQuery] EmployeeFilters filters,
        CancellationToken cancellationToken) =>
        Ok(await employees.StatsAsync(
            Query(filters with { Status = null }),
            cancellationToken));

    // How complete and audit-ready the company's employee records are.
    //
    // The dashboard tile scored this in the browser off whatever employees were loaded,
    // so a company with four hundred people saw an average computed from a page's worth
    // of them and "profiles below target" counted only the ones on screen.
    //
    // Gated beyond the floor like the other aggregates: it rolls up the whole register
    // and names the least complete people in it. Somebody's own completion card is
    // /employees/{id}/profile-completion.
    [HttpGet("data-quality")]
    [ProducesResponseType<DataQualityDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> DataQuality(
        [FromQuery] int lowest = 10,
        CancellationToken cancellationToken = default) =>
        Ok(await dataQuality.SummaryAsync(Caller(), lowest, cancellationToken));

    // One profile's completion, for the card on somebody's own record. Narrowed by
    // Viewer in the service, like the documents and tasks routes below: at Self scope it
    // resolves to the caller's own, which is what lets one route serve both My Profile
    // and HR's view of a colleague.
    [HttpGet("{id:guid}/profile-completion")]
    [ProducesResponseType<ProfileCompletionDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> ProfileCompletion(
        Guid id,
        CancellationToken cancellationToken)
    {
        ProfileCompletionDto? completion =
            await dataQuality.ForAsync(id, Caller(), cancellationToken);

        return completion is null
            ? Failure<ProfileCompletionDto>(MoteeStatusCodes.NotFound, "Employee not found.")
            : Ok(completion);
    }

    // Queued rather than streamed. A tenant with thousands of people would hold the
    // request open while the whole file is built, and the caller gets nothing until
    // it finishes. The job emails a link when it is done.
    [HttpPost("export")]
    [ProducesResponseType<ExportJobDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Export)]
    public async Task<IActionResult> Export(
        [FromServices] IExportService exports,
        CancellationToken cancellationToken,
        [FromBody] ExportEmployeesRequest? body = null)
    {
        // "Export everyone I can see" is a real request, so an absent body is not an
        // error — it is the unfiltered case.
        ExportEmployeesRequest request = body ?? new ExportEmployeesRequest();

        EmployeeQuery query = Query(request.Filters);

        // The requester's scope is captured now and replayed when the job runs, so a
        // queued export can never see more than the person who asked for it could.
        ExportJobDto job = await exports.RequestEmployeeExportAsync(
            new EmployeeExportFilters
            {
                Scope = query.Scope,
                ViewerEmployeeId = query.ViewerEmployeeId,
                Search = query.Search,
                DepartmentId = query.DepartmentId,
                Status = query.Status,
                EmploymentType = query.EmploymentType,
                WorkMode = query.WorkMode,
                StartedFrom = query.StartedFrom,
                StartedTo = query.StartedTo,
                Columns = request.Columns,
            },
            cancellationToken);

        return CreatedEnvelope(job, "Export started. We will email you when it is ready.");
    }

    // So the column picker is built from what the server actually writes, rather than
    // a list the frontend keeps in step by hand.
    [HttpGet("export/columns")]
    [ProducesResponseType<IReadOnlyList<ExportColumnDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Export)]
    public IActionResult ExportColumns() =>
        Ok(EmployeeExportColumns.All
            .Select(column => new ExportColumnDto { Key = column.Key, Label = column.Header })
            .ToList());

    // The scope is the caller's, never the request's — a filter narrows what they may
    // already see and can never widen it.
    private EmployeeQuery Query(EmployeeFilters filters) => new()
    {
        Scope = GrantedScope(),
        ViewerEmployeeId = ViewerEmployeeId(),
        Search = filters.Search,
        DepartmentId = filters.DepartmentId,
        Status = filters.Status,
        EmploymentType = filters.EmploymentType,
        WorkMode = filters.WorkMode,
        StartedFrom = filters.StartedFrom,
        StartedTo = filters.StartedTo,
        AccountStatus = filters.AccountStatus,
    };

    [HttpGet("{id:guid}")]
    [ProducesResponseType<EmployeeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        // Reached through the same narrowing as the list, so a Team-scoped manager
        // cannot fetch someone outside their team by guessing an id. Unpaged, or a
        // reachable colleague on page 2 would read as not found.
        IReadOnlyList<EmployeeListItemDto> reachable = await employees.ExportAsync(
            new EmployeeQuery { Scope = GrantedScope(), ViewerEmployeeId = ViewerEmployeeId() },
            cancellationToken);

        if (!reachable.Any(employee => employee.Id == id))
        {
            return Failure<EmployeeDto>(MoteeStatusCodes.NotFound, "Employee not found.");
        }

        EmployeeDto? found = await employees.GetAsync(id, cancellationToken);

        return found is null
            ? Failure<EmployeeDto>(MoteeStatusCodes.NotFound, "Employee not found.")
            : Ok(found);
    }

    [HttpPost]
    [ProducesResponseType<EmployeeDto>(StatusCodes.Status201Created)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> Create(
        EmployeeRequest request,
        CancellationToken cancellationToken)
    {
        ValidationResult validation = await validator.ValidateAsync(request, cancellationToken);

        if (!validation.IsValid)
        {
            return Failure<EmployeeDto>(
                MoteeStatusCodes.InvalidRequest,
                string.Join(" ", validation.Errors.Select(error => error.ErrorMessage)));
        }

        if (request.Medical is not null && !await CanWriteMedicalAsync(cancellationToken))
        {
            return Failure<EmployeeDto>(MoteeStatusCodes.Forbidden, MedicalDenied);
        }

        // The same gate the invite path has. This form is also a recruiter's, and
        // organization.employees — which they hold — is not permission to set pay.
        if (request.StartingSalary is not null && !await CanWritePayAsync(cancellationToken))
        {
            return Failure<EmployeeDto>(MoteeStatusCodes.Forbidden, PayDenied);
        }

        // Nobody is typed in without saying who they report to, once there is anybody to
        // report to — see IEmployeeService.NeedsManagerAsync. The company's first
        // employees are the exception, and the owner stands in for them.
        if (request.ManagerId is null && await employees.NeedsManagerAsync(cancellationToken))
        {
            return Failure<EmployeeDto>(
                StatusFor(EmployeeOutcome.ManagerRequired),
                MessageFor(EmployeeOutcome.ManagerRequired));
        }

        // Manual, because this is the manual endpoint. The caller does not get a say.
        EmployeeResult result = await employees.CreateAsync(
            request, OnboardingMethod.Manual, cancellationToken);

        return result.Succeeded
            ? CreatedEnvelope(result.Employee!, "Employee created.")
            : Failure<EmployeeDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    // Health data is not part of the employee record, so it has its own endpoint and
    // its own permission. Returning it beside the profile would hand it to every Line
    // Manager who can open one of their reports.
    [HttpGet("{id:guid}/medical")]
    [ProducesResponseType<MedicalDto>(StatusCodes.Status200OK)]
    [RequiresPermission(MedicalModule, PermissionAction.View)]
    public async Task<IActionResult> Medical(Guid id, CancellationToken cancellationToken)
    {
        // Narrowed as well as permissioned. employee.medical says this caller may read
        // health data; it does not say whose, and a grant at Department or DirectReports
        // scope reached the whole company here by putting an id in the URL. Found while
        // closing the same gap on the writes, and worth more than those: this is the one
        // endpoint in the module that returns clinical information.
        if (!await ReachesAsync(id, cancellationToken))
        {
            return NotReachable<MedicalDto>();
        }

        // An employee with nothing recorded is an empty block, not a 404 — the form
        // needs somewhere to write the first time too.
        MedicalDto? medical = await employees.GetMedicalAsync(id, cancellationToken);

        if (await employees.GetAsync(id, cancellationToken) is not EmployeeDto employee)
        {
            return Failure<MedicalDto>(MoteeStatusCodes.NotFound, "Employee not found.");
        }

        // The employee's version either way, including on the empty block: the first
        // save of a medical block still goes through the employee form, and a form with
        // no token to send is a form this cannot protect.
        return Ok((medical ?? new MedicalDto()) with { RowVersion = employee.RowVersion });
    }

    // The guarantors somebody named when they joined.
    //
    // Read-only here on purpose: they are collected once, as a pair, on the joiner's
    // own form, and the joiner pack is where they are written. Until now that was the
    // only place they existed at all — the pack is reached with a one-time join token,
    // so once it was spent the guarantors were stored and readable nowhere.
    //
    // Behind the employees module rather than a permission of its own: a guarantor is
    // somebody's named referee, not health or payroll data, and it sits on the profile
    // beside everything else that permission already covers.
    [HttpGet("{id:guid}/guarantors")]
    [ProducesResponseType<IReadOnlyList<GuarantorDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Guarantors(Guid id, CancellationToken cancellationToken)
    {
        // Narrowed through the same reach as the profile, and this is not optional.
        //
        // SelfServicePolicy grants every signed-in employee View on this module at Self
        // scope, so the permission attribute alone lets anybody past — it says they may
        // read an employee, not which one. Without this check any member of staff could
        // read any colleague's guarantors by putting their id in the URL, and a
        // guarantor is an external person's name, address and phone number.
        //
        // It is also what makes this endpoint serve self-service: Self scope reaches the
        // caller's own record, so somebody reading their own guarantors on My Profile
        // needs no separate /employees/me route.
        IReadOnlyList<EmployeeListItemDto> reachable = await employees.ExportAsync(
            new EmployeeQuery { Scope = GrantedScope(), ViewerEmployeeId = ViewerEmployeeId() },
            cancellationToken);

        if (!reachable.Any(employee => employee.Id == id))
        {
            return Failure<IReadOnlyList<GuarantorDto>>(
                MoteeStatusCodes.NotFound, "Employee not found.");
        }

        // Empty rather than a 404 for somebody who never had a pack: a UK joiner is
        // asked for none, and anybody added straight to the directory never filled one
        // in. The absence is the answer, not a missing record.
        return Ok(await joinerPacks.GuarantorsForEmployeeAsync(id, cancellationToken));
    }

    // What they filed during onboarding: passport, proof of address, guarantor IDs.
    //
    // Same reach check as the guarantors above, and for a stronger reason — these are
    // identity documents, and the permission attribute alone would let any member of
    // staff read a colleague's passport by putting their id in the URL.
    //
    // Each document carries its file id and no link. The file is fetched through
    // GET /files/{id}/download, which re-checks permission per request rather than
    // handing out a presigned URL that is unauthenticated for its whole lifetime.
    [HttpGet("{id:guid}/joiner-documents")]
    [ProducesResponseType<IReadOnlyList<JoinerDocumentDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> JoinerDocuments(Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<EmployeeListItemDto> reachable = await employees.ExportAsync(
            new EmployeeQuery { Scope = GrantedScope(), ViewerEmployeeId = ViewerEmployeeId() },
            cancellationToken);

        if (!reachable.Any(employee => employee.Id == id))
        {
            return Failure<IReadOnlyList<JoinerDocumentDto>>(
                MoteeStatusCodes.NotFound, "Employee not found.");
        }

        return Ok(await joinerPacks.DocumentsForEmployeeAsync(id, cancellationToken));
    }

    // Everything on this person's file: assigned to everybody, assigned to their
    // department, shared with them by name, or uploaded by them.
    //
    // Not a filter on the documents list, because a document has no employee column to
    // filter by — which of those four routes reached them is the answer, and only the
    // service resolving all four can give it.
    //
    // Self-service grants every employee View on the filing module at Self scope, so the
    // attribute says somebody may read a file without saying whose. The reach check
    // inside the service is what names it, and it is also what lets this one route serve
    // both My Profile and HR's view of a colleague.
    [HttpGet("{id:guid}/documents")]
    [ProducesResponseType<IReadOnlyList<DocumentDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(DocumentsModule, PermissionAction.View)]
    public async Task<IActionResult> Documents(
        Guid id,
        [FromServices] IDocumentService documents,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<DocumentDto>? onFile = await documents.ForEmployeeAsync(
            Caller(), id, cancellationToken);

        return onFile is null
            ? Failure<IReadOnlyList<DocumentDto>>(
                MoteeStatusCodes.NotFound, "Employee not found.")
            : Ok(onFile);
    }

    // The Tasks tile on a profile.
    //
    // Here rather than as an assignee filter on GET /tasks, which carries no permission
    // module at all — a task list is somebody's own work, so that route resolves the
    // person from the session and takes no id. An assignee id there would let any
    // signed-in employee read a colleague's. This widens the rule only for somebody who
    // can already open the profile, and the reach check is what holds that line: with
    // self-service's Self scope it resolves to their own list and nothing else.
    [HttpGet("{id:guid}/tasks")]
    [ProducesResponseType<PagedResult<TaskItemDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Tasks(
        Guid id,
        [FromQuery] TaskQuery query,
        [FromServices] ITaskService tasks,
        CancellationToken cancellationToken)
    {
        PagedResult<TaskItemDto>? theirs = await tasks.ForEmployeeAsync(
            Caller(), id, query, cancellationToken);

        return theirs is null
            ? Failure<PagedResult<TaskItemDto>>(
                MoteeStatusCodes.NotFound, "Employee not found.")
            : Ok(theirs);
    }

    // The log of what this person has asked to have corrected, and what was decided.
    //
    // Narrowed through the same reach as the profile, and for the same reason the
    // guarantors read is: SelfServicePolicy grants every signed-in employee View on
    // this module at Self scope, so the attribute alone says somebody may read an
    // employee without saying which one. The narrowing is also what lets this serve
    // My Profile — Self scope reaches the caller's own record.
    [HttpGet("{id:guid}/change-requests")]
    [ProducesResponseType<IReadOnlyList<ChangeRequestDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> ChangeRequests(
        Guid id,
        [FromServices] IChangeRequestService changeRequests,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<EmployeeListItemDto> reachable = await employees.ExportAsync(
            new EmployeeQuery { Scope = GrantedScope(), ViewerEmployeeId = ViewerEmployeeId() },
            cancellationToken);

        if (!reachable.Any(employee => employee.Id == id))
        {
            return Failure<IReadOnlyList<ChangeRequestDto>>(
                MoteeStatusCodes.NotFound, "Employee not found.");
        }

        return Ok(await changeRequests.ForEmployeeAsync(id, cancellationToken));
    }

    // Behind the row actions: Deactivate, Start Offboarding, Delete, Restore. Kept
    // apart from Update so a status change is a deliberate act, not something that
    // rides along with a form save.
    [HttpPost("{id:guid}/status")]
    [ProducesResponseType<EmployeeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> ChangeStatus(
        Guid id,
        ChangeEmployeeStatusRequest request,
        CancellationToken cancellationToken)
    {
        if (await RefusedWriteAsync<EmployeeDto>(id, cancellationToken) is IActionResult refused)
        {
            return refused;
        }

        EmployeeResult result = await employees.ChangeStatusAsync(id, request.Status, cancellationToken);

        return result.Succeeded
            ? Ok(result.Employee!, $"Employee moved to {request.Status}.")
            : Failure<EmployeeDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    // The profile photo. Two steps, like the company logo and the verification
    // certificate: the bytes go to POST /files with purpose employeeAvatar, which applies
    // the 2 MB image rule, and this records which file is the photo.
    //
    // Apart from Update because a photo is an upload, not a field on the form — and
    // because until this existed there was no way to change one at all. The frontend
    // already uploaded the file and refetched the directory expecting the picture to
    // move, so changing somebody's photo stored the bytes and showed the old one.
    //
    // HR's path applies straight away. An employee changing their own photo raises a
    // change request against the same field and it applies when somebody approves it,
    // which is why there is no self-service route here.
    [HttpPut("{id:guid}/avatar")]
    [ProducesResponseType<EmployeeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SetAvatar(
        Guid id,
        EmployeeAvatarRequest request,
        CancellationToken cancellationToken)
    {
        if (await RefusedWriteAsync<EmployeeDto>(id, cancellationToken) is IActionResult refused)
        {
            return refused;
        }

        EmployeeResult result = await employees.SetAvatarAsync(
            id, request.FileId, cancellationToken);

        return result.Succeeded
            ? Ok(result.Employee!, "Profile photo updated.")
            : Failure<EmployeeDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    // The stored file is left to the nightly sweep rather than deleted here, so a photo
    // removed by mistake is recoverable for thirty days.
    [HttpDelete("{id:guid}/avatar")]
    [ProducesResponseType<EmployeeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> RemoveAvatar(Guid id, CancellationToken cancellationToken)
    {
        if (await RefusedWriteAsync<EmployeeDto>(id, cancellationToken) is IActionResult refused)
        {
            return refused;
        }

        EmployeeResult result = await employees.RemoveAvatarAsync(id, cancellationToken);

        return result.Succeeded
            ? Ok(result.Employee!, "Profile photo removed.")
            : Failure<EmployeeDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    // The other half of Delete, and the reason it takes no status: one Restore button
    // serves every row in the Deleted tab, and what each row should go back to is on the
    // record. Sending a status instead meant the button sent Active for everybody, which
    // rehired leavers and reopened their accounts.
    [HttpPost("{id:guid}/restore")]
    [ProducesResponseType<EmployeeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Restore(Guid id, CancellationToken cancellationToken)
    {
        if (await RefusedWriteAsync<EmployeeDto>(id, cancellationToken) is IActionResult refused)
        {
            return refused;
        }

        EmployeeResult result = await employees.RestoreAsync(id, cancellationToken);

        return result.Succeeded
            ? Ok(result.Employee!, $"Employee restored as {result.Employee!.Status}.")
            : Failure<EmployeeDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    // Soft delete: the row moves to the Deleted tab rather than being removed, so
    // history and anyone who reported to them survive.
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Delete)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        if (await RefusedWriteAsync<object?>(id, cancellationToken) is IActionResult refused)
        {
            return refused;
        }

        EmployeeResult result = await employees.ChangeStatusAsync(
            id, EmployeeStatus.Deleted, cancellationToken);

        return result.Succeeded
            ? Ok<object?>(null, "Employee deleted.")
            : Failure<object?>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    // Creates the employee as Pending and emails them a link to finish their own
    // profile. The token is returned only outside Production, so a developer can
    // follow the link without a mailbox.
    [HttpPost("invite")]
    [ProducesResponseType<EmployeeInvitedResponse>(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> Invite(
        InviteRequest request,
        [FromServices] IEmployeeInvitationService invitations,
        [FromServices] IValidator<InviteRequest> inviteValidator,
        [FromServices] IDebugMode debugMode,
        CancellationToken cancellationToken)
    {
        ValidationResult validation = await inviteValidator.ValidateAsync(request, cancellationToken);

        if (!validation.IsValid)
        {
            return Failure<object>(
                MoteeStatusCodes.InvalidRequest,
                string.Join(" ", validation.Errors.Select(error => error.ErrorMessage)));
        }

        if (request.StartingSalary is not null && !await CanWritePayAsync(cancellationToken))
        {
            return Failure<object>(MoteeStatusCodes.Forbidden, PayDenied);
        }

        // The same rule as the manual form: an invitation is somebody being taken on,
        // and the invite screen asks for a manager for exactly this reason.
        if (request.ManagerId is null && await employees.NeedsManagerAsync(cancellationToken))
        {
            return Failure<object>(
                StatusFor(EmployeeOutcome.ManagerRequired),
                MessageFor(EmployeeOutcome.ManagerRequired));
        }

        InviteResult result = await invitations.InviteAsync(request, cancellationToken);

        if (!result.Succeeded)
        {
            return Failure<object>(StatusFor(result.Outcome), MessageFor(result.Outcome));
        }

        return CreatedEnvelope(
            new EmployeeInvitedResponse
            {
                Employee = result.Employee,
                ExpiresAt = result.ExpiresAt,

                // Development only. The mailbox round-trip is what proves the person
                // joining controls the address; returning the raw token replaces that
                // proof with "whoever could call this endpoint". Only token_hash is
                // stored precisely so the raw value never has to exist outside the
                // email, and a response body is exactly where it leaks into devtools,
                // proxy logs and frontend error reporting.
                JoinToken = debugMode.Enabled ? result.Token : null,
            },
            "Invitation sent.");
    }

    // The way in for everyone added by Manual Entry or Bulk Upload, who have a record
    // but no account — and the Resend Invite row action, which is the same act.
    // Issuing revokes any earlier link, so only the newest one works.
    [HttpPost("{id:guid}/invitation")]
    [ProducesResponseType<InvitationIssuedResponse>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> IssueInvitation(
        Guid id,
        [FromServices] IEmployeeInvitationService invitations,
        [FromServices] IDebugMode debugMode,
        CancellationToken cancellationToken)
    {
        if (!await ReachesAsync(id, cancellationToken))
        {
            return NotReachable<object>();
        }

        IssueInviteResult result = await invitations.IssueAsync(id, cancellationToken);

        return result.Succeeded
            ? Ok(
                new InvitationIssuedResponse
                {
                    ExpiresAt = result.ExpiresAt,
                    JoinToken = debugMode.Enabled ? result.Token : null,
                },
                "Invitation sent.")
            : Failure<object>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    // Withdrawn before it was used — someone who left between offer and start date.
    [HttpDelete("{id:guid}/invitation")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> RevokeInvitation(
        Guid id,
        [FromServices] IEmployeeInvitationService invitations,
        CancellationToken cancellationToken)
    {
        if (!await ReachesAsync(id, cancellationToken))
        {
            return NotReachable<object?>();
        }

        IssueInviteResult result = await invitations.RevokeAsync(id, cancellationToken);

        return result.Succeeded
            ? Ok<object?>(null, "Invitation revoked.")
            : Failure<object?>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    // Who has been invited and not joined. Expired ones stay on the list: they are
    // exactly the people worth chasing.
    // Names and email addresses of everybody mid-joining, which is an HR worklist
    // rather than anything an employee needs.
    [HttpGet("invitations")]
    [ProducesResponseType<IReadOnlyList<PendingInvitationDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View, MinimumScope = DataScopeKind.DirectReports)]
    public async Task<IActionResult> PendingInvitations(
        [FromServices] IEmployeeInvitationService invitations,
        CancellationToken cancellationToken) =>
        Ok(await invitations.PendingAsync(cancellationToken));

    // The file HR fills in, generated from the same column list the import reads. A
    // template kept by hand on the other side is how bulk upload ended up shipping
    // one where every row failed validation.
    [HttpGet("import/template")]
    [RequiresPermission(Module, PermissionAction.Create)]
    public IActionResult ImportTemplate() =>
        File(
            System.Text.Encoding.UTF8.GetBytes(EmployeeImportColumns.TemplateCsv()),
            "text/csv",
            "employee-import-template.csv");

    // What each column means and whether it is required, so the upload screen can
    // show guidance without keeping its own copy of the list.
    [HttpGet("import/columns")]
    [ProducesResponseType<IReadOnlyList<ImportColumn>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public IActionResult ImportColumns() => Ok(EmployeeImportColumns.All);

    // The frontend parses the CSV and posts the rows. Valid rows commit; invalid ones
    // come back with their line number so one typo does not reject the whole file.
    [HttpPost("import")]
    [ProducesResponseType<EmployeeImportResult>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Create)]
    public async Task<IActionResult> Import(
        EmployeeImportRequest request,
        [FromServices] IEmployeeImportService import,
        CancellationToken cancellationToken)
    {
        if (request.Rows.Count > MaxImportRows)
        {
            return Failure<EmployeeImportResult>(
                MoteeStatusCodes.InvalidRequest,
                $"Upload at most {MaxImportRows:N0} rows at a time.");
        }

        // The same gate the manual form and the invitation have. Refused outright
        // rather than imported with the salaries stripped: a file of two hundred people
        // that comes back "200 imported" having dropped every figure in it is worse
        // than one that comes back refused, because nothing says to look.
        if (request.Rows.Any(row => row.StartingSalary is not null)
            && !await CanWritePayAsync(cancellationToken))
        {
            return Failure<EmployeeImportResult>(MoteeStatusCodes.Forbidden, PayDenied);
        }

        EmployeeImportResult result = await import.ImportAsync(
            request.Rows, request.SendInvitations, request.Kind, cancellationToken);

        // Always 200: a partial import is a result to read, not a failed request.
        return Ok(
            result,
            $"{result.Imported} imported, {result.Failed} failed, "
            + $"{result.Invited} emailed a link to set a password.");
    }

    [HttpPut("{id:guid}")]
    [ProducesResponseType<EmployeeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Update(
        Guid id,
        EmployeeRequest request,
        CancellationToken cancellationToken)
    {
        // Before the validation, deliberately. A caller who may not touch this record
        // should not learn from us whether their payload would have been accepted.
        if (await RefusedWriteAsync<EmployeeDto>(id, cancellationToken) is IActionResult refused)
        {
            return refused;
        }

        ValidationResult validation = await validator.ValidateAsync(request, cancellationToken);

        if (!validation.IsValid)
        {
            return Failure<EmployeeDto>(
                MoteeStatusCodes.InvalidRequest,
                string.Join(" ", validation.Errors.Select(error => error.ErrorMessage)));
        }

        if (request.Medical is not null && !await CanWriteMedicalAsync(cancellationToken))
        {
            return Failure<EmployeeDto>(MoteeStatusCodes.Forbidden, MedicalDenied);
        }

        EmployeeResult result = await employees.UpdateAsync(id, request, cancellationToken);

        return result.Succeeded
            ? Ok(result.Employee!, "Employee updated.")
            : Failure<EmployeeDto>(StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    // Pay rides inside the invite form the same way the medical block rides inside the
    // employee form, and for the same reason the endpoint's own permission cannot
    // express it: HrManager, LineManager and Recruiter all hold organization.employees
    // and none of them holds employee.pay, so inviting somebody was a way to set a
    // salary without the permission that exists for exactly that.
    private async Task<bool> CanWritePayAsync(CancellationToken cancellationToken) =>
        await HoldsAsync(PayModule, cancellationToken);

    // The medical block rides inside the employee form, so the endpoint's own
    // permission cannot express it: someone may create employees without being
    // allowed to record health data. Resolved the same way the handler does.
    private Task<bool> CanWriteMedicalAsync(CancellationToken cancellationToken) =>
        HoldsAsync(MedicalModule, cancellationToken);

    private async Task<bool> HoldsAsync(string module, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirst(MoteeClaimTypes.Subject)?.Value, out Guid userId))
        {
            return false;
        }

        ResolvedPermissions held = await userPermissions.ForAsync(userId, cancellationToken);

        // Same resolution the handler uses, including the owner bypass. Reading the
        // role claim here instead is what silently denied this to everyone once
        // permissions moved into access levels.
        return held.IsOwner
            || AccessDecision.Resolve(held.Permissions, module, PermissionAction.Edit)
                .Kind != DataScopeKind.None;
    }

    private static string StatusFor(IssueInviteOutcome outcome) => outcome switch
    {
        IssueInviteOutcome.EmployeeNotFound => MoteeStatusCodes.NotFound,

        // Conflict rather than a bad request: nothing about the request was wrong,
        // the record is simply not in a state that can be invited.
        IssueInviteOutcome.AccountExists or IssueInviteOutcome.EmployeeNotJoinable
            or IssueInviteOutcome.NoInvitationOutstanding => MoteeStatusCodes.Conflict,

        _ => MoteeStatusCodes.InternalServerError,
    };

    private static string MessageFor(IssueInviteOutcome outcome) => outcome switch
    {
        IssueInviteOutcome.EmployeeNotFound => "Employee not found.",
        IssueInviteOutcome.AccountExists =>
            "That employee already has an account. They can sign in, or reset their password.",
        IssueInviteOutcome.EmployeeNotJoinable =>
            "That employee is leaving or has left, so they cannot be invited.",
        IssueInviteOutcome.NoInvitationOutstanding =>
            "There is no outstanding invitation for that employee.",
        _ => "Could not complete the request.",
    };

    private static string StatusFor(EmployeeOutcome outcome) => outcome switch
    {
        EmployeeOutcome.NotFound => MoteeStatusCodes.NotFound,
        EmployeeOutcome.DuplicateEmail or EmployeeOutcome.DuplicateEmployeeNumber =>
            MoteeStatusCodes.Conflict,
        EmployeeOutcome.UnknownDepartment or EmployeeOutcome.UnknownManager
            or EmployeeOutcome.ManagerRequired
            or EmployeeOutcome.ManagerCycle
            or EmployeeOutcome.UnknownDottedLineManager
            or EmployeeOutcome.SecondaryReportingNotAllowed
            or EmployeeOutcome.UnknownAccessLevel
            or EmployeeOutcome.PhotoFileNotFound
            or EmployeeOutcome.NotAPhoto => MoteeStatusCodes.InvalidRequest,
        EmployeeOutcome.InvalidStatusChange
            or EmployeeOutcome.NotDeleted
            or EmployeeOutcome.StaleVersion => MoteeStatusCodes.Conflict,
        _ => MoteeStatusCodes.InternalServerError,
    };

    private static string MessageFor(EmployeeOutcome outcome) => outcome switch
    {
        EmployeeOutcome.NotFound => "Employee not found.",
        EmployeeOutcome.DuplicateEmail => "An employee with that email already exists.",
        EmployeeOutcome.DuplicateEmployeeNumber => "That employee ID is already in use.",
        EmployeeOutcome.UnknownDepartment => "That department does not exist.",
        EmployeeOutcome.UnknownManager => "That manager does not exist.",

        // Says why it is being asked for now when it was not asked for the first
        // employee: every approval this person submits starts with their manager.
        EmployeeOutcome.ManagerRequired =>
            "Line manager is required. Approvals start with somebody's manager, so only "
            + "a company's first employees can be added without one.",
        EmployeeOutcome.ManagerCycle =>
            "That would make someone their own manager, directly or through their reports.",
        EmployeeOutcome.InvalidStatusChange =>
            "That status change is not allowed from where this employee is now.",
        EmployeeOutcome.NotDeleted =>
            "This employee has not been deleted, so there is nothing to restore.",

        // Says what to change, not just what was refused: the setting is on another
        // screen entirely, and "not allowed" alone sends somebody looking at the form.
        EmployeeOutcome.SecondaryReportingNotAllowed =>
            "A second reporting line needs a matrix structure. Change it in "
            + "Settings before assigning a project manager.",
        EmployeeOutcome.UnknownDottedLineManager =>
            "That project manager is not an employee here.",

        // Names the two reasons, because they look identical from the form: a level
        // somebody deactivated this morning is still in a stale dropdown.
        EmployeeOutcome.UnknownAccessLevel =>
            "That access level does not exist, or is not active and cannot be granted.",
        EmployeeOutcome.StaleVersion => StaleRecord,
        EmployeeOutcome.PhotoFileNotFound =>
            "That file is not one of this company's uploads.",
        EmployeeOutcome.NotAPhoto =>
            "That file is not a photo. Upload the image with purpose employeeAvatar and "
            + "send the id it gives back.",
        _ => "Could not save the employee.",
    };
}
