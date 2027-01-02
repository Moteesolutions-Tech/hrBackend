using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Motee.Application.Assets;
using Motee.Application.Attendance;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Expenses;
using Motee.Application.Leave;
using Motee.Application.Learning;
using Motee.Application.Offboarding;
using Motee.Application.Performance;
using Motee.Application.Recruitment;
using Motee.Application.Relations;
using Motee.Application.Reports;
using Motee.Domain.Attendance;
using Motee.Domain.Learning;
using Motee.Domain.Offboarding;
using Motee.Domain.Performance;
using Motee.Domain.Recruitment;
using Motee.Domain.Relations;
using Motee.Domain.Assets;
using Motee.Domain.Authorization;
using Motee.Domain.Contracts;
using Motee.Domain.Documents;
using Motee.Domain.Employees;
using Motee.Domain.Expenses;
using Motee.Domain.Leave;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Reports;


internal sealed class ReportRowProviders(
    MoteeDbContext dbContext,
    IEmployeeService employees,
    ILeaveRequestService leave,
    IExpenseClaimService expenses,
    IAssetService assets,
    IAttendanceService attendance,
    IPerformanceReviewService reviews,
    ILearningService learning,
    IOffboardingService offboarding,
    ICandidateService candidates,
    IErCaseService cases,
    Authorization.EmployeeReach reach,
    ReportLookups lookups)
{

    public async Task<PagedResult<IReadOnlyDictionary<string, string?>>> RowsAsync(
        ReportDataset dataset,
        DataScope scope,
        Guid? viewerEmployeeId,
        IReadOnlyDictionary<string, string?>? filters,
        PagedQuery page,
        DateOnly asOf,
        CancellationToken cancellationToken) =>
        dataset.Key switch
        {
            "employees" => await EmployeesAsync(
                dataset, scope, viewerEmployeeId, filters, page, asOf, cancellationToken),
            "leave" => await LeaveAsync(
                dataset, scope, viewerEmployeeId, filters, page, cancellationToken),
            "attendance" => await AttendanceAsync(
                dataset, scope, viewerEmployeeId, filters, page, cancellationToken),
            "performance" => await PerformanceAsync(
                dataset, scope, viewerEmployeeId, filters, page, cancellationToken),
            "learning" => await LearningAsync(
                dataset, scope, viewerEmployeeId, filters, page, cancellationToken),
            "onboarding" => await OnboardingAsync(
                dataset, scope, viewerEmployeeId, filters, page, asOf, cancellationToken),
            "offboarding" => await OffboardingAsync(
                dataset, filters, page, cancellationToken),
            "recruitment" => await RecruitmentAsync(dataset, filters, page, cancellationToken),

            // One register, three datasets: the two narrower ones fix the group.
            "er-cases" => await CasesAsync(dataset, null, filters, page, cancellationToken),
            "disciplinary" => await CasesAsync(
                dataset, CaseGroup.Disciplinary, filters, page, cancellationToken),
            "grievance" => await CasesAsync(
                dataset, CaseGroup.Grievance, filters, page, cancellationToken),
            "expenses" => await ExpensesAsync(
                dataset, scope, viewerEmployeeId, filters, page, cancellationToken),
            "assets" => await AssetsAsync(
                dataset, scope, viewerEmployeeId, filters, page, cancellationToken),
            "document-acknowledgement" => await AcknowledgementsAsync(
                dataset, scope, viewerEmployeeId, filters, page, cancellationToken),

            // Unreachable through the service, which checks the catalogue first. Here
            // so that adding a dataset to the catalogue without a provider fails loudly
            // in a test rather than quietly returning an empty report.
            _ => throw new InvalidOperationException(
                $"No row provider for report dataset '{dataset.Key}'."),
        };

    // ── employees ───────────────────────────────────────────────────────────

    private async Task<PagedResult<IReadOnlyDictionary<string, string?>>> EmployeesAsync(
        ReportDataset dataset,
        DataScope scope,
        Guid? viewerEmployeeId,
        IReadOnlyDictionary<string, string?>? filters,
        PagedQuery page,
        DateOnly asOf,
        CancellationToken cancellationToken)
    {
        Guid? departmentId = await DepartmentIdAsync(
            Filter(filters, "department"), cancellationToken);

        if (Filter(filters, "department") is not null && departmentId is null)
        {
            return Empty(page);
        }

        if (!TryParse<EmployeeStatus>(Filter(filters, "status"), out EmployeeStatus? status))
        {
            return Empty(page);
        }

        if (!TryParse<EmploymentType>(
                Filter(filters, "employmentType"), out EmploymentType? employmentType))
        {
            return Empty(page);
        }

        if (!TryParse<WorkMode>(Filter(filters, "workMode"), out WorkMode? workMode))
        {
            return Empty(page);
        }

        // Declared filterable in the catalogue and read by nobody until now, so a report
        // filtered by start date came back as the whole roster — the same fault the
        // grade and gender columns had, and the reason the note below exists. Found
        // building the summary, which honours it: a total that narrowed on a date its
        // own rows ignored would be a figure contradicting the table under it.
        //
        // An exact day, not a range. One value cannot express two bounds, and the
        // dataset's contract is a contains for text and an exact match for everything
        // else. The leave dataset's own startDate is a lower bound because its column is
        // headed "From" and means one; this one is headed "Start Date" and means a day.
        DateOnly? startedOn = Date(Filter(filters, "startDate"));

        if (Filter(filters, "startDate") is not null && startedOn is null)
        {
            return Empty(page);
        }

        // Unpaged from the service, then paged here. ExportAsync is the unpaged read —
        // the same one the CSV export uses — because a report's filters narrow after
        // the scope does, and paging before that would give short pages.
        IReadOnlyList<EmployeeListItemDto> rows = await employees.ExportAsync(
            new EmployeeQuery
            {
                // The caller's own scope, resolved per dataset. Not Everything: a
                // team-scoped manager's report covers their team, exactly as their
                // screen does.
                Scope = scope,
                ViewerEmployeeId = viewerEmployeeId,

                // Name and job title are both fed to the service's one search box.
                //
                // Which does not search job titles: it matches first name, last name,
                // email and department name. So a jobTitle filter finds only the
                // coincidences — "Engineer" matching an Engineering department — and
                // little else. Left as it is rather than quietly widened, because
                // changing what the search covers changes every screen that uses it;
                // raised with the frontend instead. The comment that used to sit here
                // claimed it matched across both, which is how this went unnoticed.
                // fullName only. Job title used to be fed in here as a fallback, and
                // the employee service's search box matches first name, last name, email
                // and department — not job title — so a jobTitle filter quietly returned
                // the whole roster. It has its own exact match below instead.
                Search = Filter(filters, "fullName"),
                DepartmentId = departmentId,
                Status = status,
                EmploymentType = employmentType,

                // Both ends, which the query treats as inclusive — so one date asks for
                // that one day.
                StartedFrom = startedOn,
                StartedTo = startedOn,
            },
            cancellationToken);

        // Read for the narrowed set only, after the scope has done its work, so a
        // team-scoped manager's report does not pull the company's pay and dates of
        // birth out of the database on the way to being thrown away.
        EmployeeExtras extras = await ExtrasAsync(
            [.. rows.Select(employee => employee.Id)], cancellationToken);

        return Page(
            rows.Select(employee => Row(dataset, key => key switch
            {
                "employeeNumber" => employee.EmployeeNumber,
                "fullName" => employee.Name,
                "email" => employee.Email,
                "phone" => employee.Phone,
                "jobTitle" => employee.JobTitle,
                "department" => employee.Department,
                "employmentType" => employee.EmploymentType?.ToString(),
                "grade" => extras.Grade.GetValueOrDefault(employee.Id),
                "gender" => extras.Gender.GetValueOrDefault(employee.Id),
                "workMode" => employee.WorkMode?.ToString(),
                "workLocation" => employee.WorkLocation,
                "region" => Region(employee, extras),
                "manager" => employee.ManagerName,
                "directReports" => Count(employee.DirectReportCount),
                "age" => AgeOn(extras.DateOfBirth.GetValueOrDefault(employee.Id), asOf),
                "tenureYears" => TenureOn(employee.StartDate, asOf),
                "startDate" => Day(employee.StartDate),
                "status" => employee.Status.ToString(),

                // Null, not zero, when there is no contract on file: an employee whose
                // pay is not recorded has not been recorded as earning nothing.
                "salary" => extras.Salary.TryGetValue(employee.Id, out decimal pay)
                    ? Amount(pay)
                    : null,

                _ => null,
            })),
            page,

            // Applied here because the employee service has no filter for any of these.
            // Safe at this point and only at this point: the read above is unpaged, so
            // Page narrows before it slices. Filtering after a paged read would give
            // short pages under a total that counted the rows it had just dropped.
            //
            // Grade and gender were declared filterable in the catalogue and read by
            // nobody, so a report filtered by either came back as the whole roster.
            Narrow(
                ("workMode", workMode?.ToString()),
                ("grade", Filter(filters, "grade")),
                ("gender", Filter(filters, "gender")),

                // The whole title, ignoring capitals, which is the rule grade and gender
                // already use. "Engineer" does not match "Senior Engineer": the screen
                // offers the titles it found, so a filter is a choice from a list rather
                // than something typed.
                ("jobTitle", Filter(filters, "jobTitle"))));
    }

    // The fields the roster report needs that the employee list DTO does not carry.
    //
    // Deliberately not added to EmployeeListItemDto, which every employee screen reads:
    // gender, date of birth and pay do not belong in a general list payload, and putting
    // them there would widen who sees them to everybody holding View on employees. Here
    // they are read once, for one report, behind that report's own gates.
    private sealed record EmployeeExtras
    {
        public required IReadOnlyDictionary<Guid, string?> Gender { get; init; }

        public required IReadOnlyDictionary<Guid, string?> Grade { get; init; }

        public required IReadOnlyDictionary<Guid, DateOnly?> DateOfBirth { get; init; }

        public required IReadOnlyDictionary<Guid, Guid?> BranchId { get; init; }

        public required IReadOnlyDictionary<Guid, string?> BranchRegion { get; init; }

        public required IReadOnlyDictionary<Guid, decimal> Salary { get; init; }
    }

    private async Task<EmployeeExtras> ExtrasAsync(
        IReadOnlyList<Guid> ids,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return new EmployeeExtras
            {
                Gender = new Dictionary<Guid, string?>(),
                Grade = new Dictionary<Guid, string?>(),
                DateOfBirth = new Dictionary<Guid, DateOnly?>(),
                BranchId = new Dictionary<Guid, Guid?>(),
                BranchRegion = new Dictionary<Guid, string?>(),
                Salary = new Dictionary<Guid, decimal>(),
            };
        }

        List<EmployeeFacts> facts = await dbContext.Employees
            .AsNoTracking()
            .Where(employee => ids.Contains(employee.Id))
            .Select(employee => new EmployeeFacts
            {
                Id = employee.Id,
                Gender = employee.Gender,
                Grade = employee.Grade,
                DateOfBirth = employee.DateOfBirth,
                BranchId = employee.BranchId,
            })
            .ToListAsync(cancellationToken);

        // Region prefers the branch's own region and falls back to its city, matching
        // the chain the reports screen uses.
        Dictionary<Guid, string?> regions = await dbContext.Branches
            .AsNoTracking()
            .ToDictionaryAsync(
                branch => branch.Id,
                branch => branch.Region ?? branch.City,
                cancellationToken);

        // The active contract, latest first where somebody has more than one — a
        // renewal signed before the old one ends is the normal case, and the new terms
        // are the ones that answer "what do they earn".
        List<ContractPay> pay = await dbContext.Contracts
            .AsNoTracking()
            .Where(contract =>
                ids.Contains(contract.EmployeeId)
                && contract.Status == ContractStatus.Active
                && !contract.IsArchived
                && contract.Salary != null)
            .OrderByDescending(contract => contract.StartDate)
            .Select(contract => new ContractPay
            {
                EmployeeId = contract.EmployeeId,
                Salary = contract.Salary!.Value,
            })
            .ToListAsync(cancellationToken);

        return new EmployeeExtras
        {
            Gender = facts.ToDictionary(fact => fact.Id, fact => fact.Gender),
            Grade = facts.ToDictionary(fact => fact.Id, fact => fact.Grade),
            DateOfBirth = facts.ToDictionary(fact => fact.Id, fact => fact.DateOfBirth),
            BranchId = facts.ToDictionary(fact => fact.Id, fact => fact.BranchId),
            BranchRegion = regions,

            // First wins, and the list is already ordered newest first.
            Salary = pay
                .GroupBy(row => row.EmployeeId)
                .ToDictionary(group => group.Key, group => group.First().Salary),
        };
    }

    private sealed record EmployeeFacts
    {
        public required Guid Id { get; init; }

        public string? Gender { get; init; }

        public string? Grade { get; init; }

        public DateOnly? DateOfBirth { get; init; }

        public Guid? BranchId { get; init; }
    }

    private sealed record ContractPay
    {
        public required Guid EmployeeId { get; init; }

        public required decimal Salary { get; init; }
    }

    // Branch region, then branch city, then the employee's own free-text work location.
    // "Unspecified" rather than blank at the end, because a region chart with an unnamed
    // slice is worse than one with an honest bucket.
    private static string Region(EmployeeListItemDto employee, EmployeeExtras extras)
    {
        string? region = employee.BranchId is Guid branchId
            ? extras.BranchRegion.GetValueOrDefault(branchId)
            : null;

        return Trimmed(region) ?? Trimmed(employee.WorkLocation) ?? "Unspecified";
    }

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // Calendar age, not a division by an average year: somebody born on 29 February is
    // the age their birthday says, and a report that disagrees with a passport is the
    // kind of detail that gets noticed.
    //
    // Empty rather than 0 when there is no date of birth. A chart bucketing a missing
    // age as a newborn is worse than one leaving them out.
    private static string AgeOn(DateOnly? dateOfBirth, DateOnly asOf)
    {
        if (dateOfBirth is not DateOnly born || born > asOf)
        {
            return string.Empty;
        }

        int age = asOf.Year - born.Year;

        if (born.AddYears(age) > asOf)
        {
            age--;
        }

        return Count(age);
    }

    // Tenure genuinely is a duration rather than a count of birthdays, so the average
    // year is the right divisor. One decimal place, as the screen shows it.
    private static string TenureOn(DateOnly? startDate, DateOnly asOf)
    {
        if (startDate is not DateOnly started || started > asOf)
        {
            return string.Empty;
        }

        double years = asOf.DayNumber - started.DayNumber;

        return Math.Round(years / 365.25, 1).ToString("0.#", CultureInfo.InvariantCulture);
    }

    // ── leave ───────────────────────────────────────────────────────────────

    private async Task<PagedResult<IReadOnlyDictionary<string, string?>>> LeaveAsync(
        ReportDataset dataset,
        DataScope scope,
        Guid? viewerEmployeeId,
        IReadOnlyDictionary<string, string?>? filters,
        PagedQuery page,
        CancellationToken cancellationToken)
    {
        Guid? departmentId = await DepartmentIdAsync(
            Filter(filters, "department"), cancellationToken);

        if (Filter(filters, "department") is not null && departmentId is null)
        {
            return Empty(page);
        }

        Guid? leaveTypeId = await LeaveTypeIdAsync(
            Filter(filters, "type"), cancellationToken);

        if (Filter(filters, "type") is not null && leaveTypeId is null)
        {
            return Empty(page);
        }

        if (!TryParse<LeaveRequestStatus>(
                Filter(filters, "status"), out LeaveRequestStatus? status))
        {
            return Empty(page);
        }

        DateOnly? from = Date(Filter(filters, "startDate"));

        if (Filter(filters, "startDate") is not null && from is null)
        {
            return Empty(page);
        }

        DateOnly? to = Date(Filter(filters, "endDate"));

        if (Filter(filters, "endDate") is not null && to is null)
        {
            return Empty(page);
        }

        PagedResult<LeaveRequestDto> rows = await leave.ListAsync(
            new LeaveRequestQuery
            {
                DepartmentId = departmentId,
                LeaveTypeId = leaveTypeId,
                Status = status,
                From = from,
                To = to,
                Search = Filter(filters, "employee"),
                Page = page.Page,
                PageSize = page.PageSize,
            },


            Viewer.Of(scope, viewerEmployeeId),
            cancellationToken);


        return new PagedResult<IReadOnlyDictionary<string, string?>>
        {
            Items =
            [
                .. rows.Items.Select(request => Row(dataset, key => key switch
                {
                    "employee" => request.EmployeeName,
                    "department" => request.DepartmentName,
                    "type" => request.LeaveTypeName,
                    "startDate" => Day(request.StartDate),
                    "endDate" => Day(request.EndDate),
                    "days" => Amount(request.TotalDays),
                    "isHalfDay" => request.IsHalfDay ? "true" : "false",
                    "status" => request.Status.ToString(),
                    "reason" => request.Reason,
                    "relief" => request.ReliefEmployeeName,
                    _ => null,
                })),
            ],
            Page = rows.Page,
            PageSize = rows.PageSize,
            TotalItems = rows.TotalItems,
        };
    }

    // ── attendance ──────────────────────────────────────────────────────────


    private async Task<PagedResult<IReadOnlyDictionary<string, string?>>> AttendanceAsync(
        ReportDataset dataset,
        DataScope scope,
        Guid? viewerEmployeeId,
        IReadOnlyDictionary<string, string?>? filters,
        PagedQuery page,
        CancellationToken cancellationToken)
    {
        Guid? departmentId = await DepartmentIdAsync(
            Filter(filters, "department"), cancellationToken);

        if (Filter(filters, "department") is not null && departmentId is null)
        {
            return Empty(page);
        }

        if (!TryParse<AttendanceStatus>(
                Filter(filters, "status"), out AttendanceStatus? status))
        {
            return Empty(page);
        }

        DateOnly? date = Date(Filter(filters, "date"));

        if (Filter(filters, "date") is not null && date is null)
        {
            return Empty(page);
        }

        PagedResult<AttendanceDayDto> rows = await attendance.ListAsync(
            new AttendanceQuery
            {
                DepartmentId = departmentId,
                Status = status,
                Date = date,
                Page = page.Page,
                PageSize = page.PageSize,
            },
            Viewer.Of(scope, viewerEmployeeId),
            cancellationToken);

        return new PagedResult<IReadOnlyDictionary<string, string?>>
        {
            Items =
            [
                .. rows.Items.Select(day => Row(dataset, key => key switch
                {
                    "date" => Day(day.Date),
                    "employee" => day.EmployeeName,
                    "department" => day.DepartmentName,
                    "status" => day.Status.ToString(),

                    // The clock times as the tenant would read them, not as instants:
                    // a column headed "Clock In" wants 08:57, and the offset is noise
                    // in a spreadsheet.
                    "clockIn" => Clock(day.ClockInAt),
                    "clockOut" => Clock(day.ClockOutAt),

                    // Worked rather than scheduled: the register's question is how long
                    // people were actually here.
                    "hours" => Amount(day.WorkedHours),

                    _ => null,
                })),
            ],
            Page = rows.Page,
            PageSize = rows.PageSize,
            TotalItems = rows.TotalItems,
        };
    }

    // ── performance ─────────────────────────────────────────────────────────

    private async Task<PagedResult<IReadOnlyDictionary<string, string?>>> PerformanceAsync(
        ReportDataset dataset,
        DataScope scope,
        Guid? viewerEmployeeId,
        IReadOnlyDictionary<string, string?>? filters,
        PagedQuery page,
        CancellationToken cancellationToken)
    {
        Guid? departmentId = await DepartmentIdAsync(
            Filter(filters, "department"), cancellationToken);

        if (Filter(filters, "department") is not null && departmentId is null)
        {
            return Empty(page);
        }

        if (!TryParse<ReviewStatus>(Filter(filters, "status"), out ReviewStatus? status))
        {
            return Empty(page);
        }

        PagedResult<PerformanceReviewDto> rows = await reviews.ListAsync(
            new ReviewQuery
            {
                DepartmentId = departmentId,
                Status = status,

                // The review cycle, declared filterable in the catalogue and read by
                // nobody until now — so a report narrowed to "H1 2026" came back as
                // every review ever run. In the query rather than over the page,
                // because this read is paged.
                Period = Filter(filters, "cycle"),

                Page = page.Page,
                PageSize = page.PageSize,
            },
            Viewer.Of(scope, viewerEmployeeId),
            cancellationToken);

        return new PagedResult<IReadOnlyDictionary<string, string?>>
        {
            Items =
            [
                .. rows.Items.Select(review => Row(dataset, key => key switch
                {
                    "employee" => review.EmployeeName,
                    "department" => review.DepartmentName,

                    // The cycle this review belongs to, as the screen labels it.
                    "cycle" => review.Period,

                    // Null, not zero, for a rating nobody has given: an unrated review
                    // averaged as zero would drag a department's score down for being
                    // incomplete rather than poor.
                    "self" => Count(review.SelfRating),
                    "manager" => Count(review.ManagerRating),
                    "calibrated" => Count(review.CalibratedRating),

                    "status" => review.Status.ToString(),
                    "completedAt" => Day(review.CompletedAt),
                    _ => null,
                })),
            ],
            Page = rows.Page,
            PageSize = rows.PageSize,
            TotalItems = rows.TotalItems,
        };
    }

    // ── learning ────────────────────────────────────────────────────────────

    private async Task<PagedResult<IReadOnlyDictionary<string, string?>>> LearningAsync(
        ReportDataset dataset,
        DataScope scope,
        Guid? viewerEmployeeId,
        IReadOnlyDictionary<string, string?>? filters,
        PagedQuery page,
        CancellationToken cancellationToken)
    {
        Guid? departmentId = await DepartmentIdAsync(
            Filter(filters, "department"), cancellationToken);

        if (Filter(filters, "department") is not null && departmentId is null)
        {
            return Empty(page);
        }

        if (!TryParse<EnrollmentStatus>(
                Filter(filters, "status"), out EnrollmentStatus? status))
        {
            return Empty(page);
        }

        PagedResult<EnrollmentDto> rows = await learning.EnrollmentsAsync(
            new EnrollmentQuery
            {
                DepartmentId = departmentId,
                Status = status,

                // Employee and course share the service's one search box.
                Search = Filter(filters, "employee") ?? Filter(filters, "course"),
                Page = page.Page,
                PageSize = page.PageSize,
            },
            Viewer.Of(scope, viewerEmployeeId),
            cancellationToken);

        // The course's category, which the enrolment does not carry. Read for the page's
        // courses only, so a completion-by-category chart needs no second call from the
        // client.
        List<Guid> courses = [.. rows.Items.Select(row => row.CourseId).Distinct()];

        Dictionary<Guid, string> categories = courses.Count == 0
            ? []
            : await dbContext.Courses
                .AsNoTracking()
                .Where(course => courses.Contains(course.Id))
                .ToDictionaryAsync(
                    course => course.Id,
                    course => course.Category.ToString(),
                    cancellationToken);

        return new PagedResult<IReadOnlyDictionary<string, string?>>
        {
            Items =
            [
                .. rows.Items.Select(enrolment => Row(dataset, key => key switch
                {
                    "employee" => enrolment.EmployeeName,
                    "course" => enrolment.CourseTitle,
                    "category" => categories.GetValueOrDefault(enrolment.CourseId),
                    "status" => enrolment.Status.ToString(),
                    "progress" => Count(enrolment.Progress),
                    "enrolledAt" => Day(enrolment.EnrolledOn),
                    "mandatory" => enrolment.IsMandatory ? "true" : "false",
                    _ => null,
                })),
            ],
            Page = rows.Page,
            PageSize = rows.PageSize,
            TotalItems = rows.TotalItems,
        };
    }

    // ── onboarding ──────────────────────────────────────────────────────────

    // Joiners, which is a question about the employee list rather than a register of
    // its own: the same scope-narrowed read the roster uses, windowed to the last
    // twelve months against the tenant's own today.
    private async Task<PagedResult<IReadOnlyDictionary<string, string?>>> OnboardingAsync(
        ReportDataset dataset,
        DataScope scope,
        Guid? viewerEmployeeId,
        IReadOnlyDictionary<string, string?>? filters,
        PagedQuery page,
        DateOnly asOf,
        CancellationToken cancellationToken)
    {
        Guid? departmentId = await DepartmentIdAsync(
            Filter(filters, "department"), cancellationToken);

        if (Filter(filters, "department") is not null && departmentId is null)
        {
            return Empty(page);
        }

        if (!TryParse<EmploymentType>(
                Filter(filters, "employmentType"), out EmploymentType? employmentType))
        {
            return Empty(page);
        }

        IReadOnlyList<EmployeeListItemDto> rows = await employees.ExportAsync(
            new EmployeeQuery
            {
                Scope = scope,
                ViewerEmployeeId = viewerEmployeeId,
                // employee only, for the reason the roster read gives.
                Search = Filter(filters, "employee"),
                DepartmentId = departmentId,
                EmploymentType = employmentType,

                // The window. Anybody who started in the last year, which is what the
                // screen means by onboarding.
                StartedFrom = asOf.AddYears(-1),
                StartedTo = asOf,
            },
            cancellationToken);

        EmployeeExtras extras = await ExtrasAsync(
            [.. rows.Select(employee => employee.Id)], cancellationToken);

        return Page(
            rows.Select(employee => Row(dataset, key => key switch
            {
                "employee" => employee.Name,
                "department" => employee.Department,
                "jobTitle" => employee.JobTitle,
                "employmentType" => employee.EmploymentType?.ToString(),
                "grade" => extras.Grade.GetValueOrDefault(employee.Id),
                "startDate" => Day(employee.StartDate),
                _ => null,
            })),
            page,

            // The joiner report declares grade and job title as well, over the same
            // unpaged roster read, and had the same omission. Two datasets, one each.
            Narrow(
                ("grade", Filter(filters, "grade")),
                ("jobTitle", Filter(filters, "jobTitle"))));
    }

    // ── offboarding ─────────────────────────────────────────────────────────

    private async Task<PagedResult<IReadOnlyDictionary<string, string?>>> OffboardingAsync(
        ReportDataset dataset,
        IReadOnlyDictionary<string, string?>? filters,
        PagedQuery page,
        CancellationToken cancellationToken)
    {
        Guid? departmentId = await DepartmentIdAsync(
            Filter(filters, "department"), cancellationToken);

        if (Filter(filters, "department") is not null && departmentId is null)
        {
            return Empty(page);
        }

        if (!TryParse<OffboardingStatus>(
                Filter(filters, "status"), out OffboardingStatus? status))
        {
            return Empty(page);
        }

        if (!TryParse<ExitReason>(Filter(filters, "reason"), out ExitReason? reason))
        {
            return Empty(page);
        }

        // Three states, so a tri-state parse rather than a bool: "Yes", "No", or no
        // filter at all.
        string? asked = Filter(filters, "recommend");

        bool? recommends = asked?.Trim().ToUpperInvariant() switch
        {
            "YES" or "TRUE" => true,
            "NO" or "FALSE" => false,
            _ => null,
        };

        // A value sent and not understood gives no rows, like every other filter here.
        // Without this, null meant both "nothing was asked" and "something was asked and
        // could not be read", so "recommend = Perhaps" came back as the whole register.
        if (asked is not null && recommends is null)
        {
            return Empty(page);
        }

        PagedResult<OffboardingListItemDto> rows = await offboarding.ListAsync(
            new OffboardingQuery
            {
                DepartmentId = departmentId,
                Status = status,

                // Through the query rather than over the page: filtering after the
                // service paged would leave the rows and the total disagreeing.
                Reason = reason,
                WouldRecommend = recommends,
                Page = page.Page,
                PageSize = page.PageSize,
            },
            cancellationToken);

        return new PagedResult<IReadOnlyDictionary<string, string?>>
        {
            Items =
            [
                .. rows.Items
                    .Select(leaver => Row(dataset, key => key switch
                    {
                        "employee" => leaver.EmployeeName,
                        "department" => leaver.Department,
                        "lastDay" => Day(leaver.LastWorkingDate),
                        "reason" => leaver.ExitReason.ToString(),
                        "status" => leaver.Status.ToString(),

                        // Yes / No / empty rather than true / false, because this one
                        // is read on screen as an answer somebody gave, and an empty
                        // cell says "not asked" more clearly than "false" ever could.
                        "recommend" => leaver.ExitInterviewWouldRecommend switch
                        {
                            true => "Yes",
                            false => "No",
                            null => string.Empty,
                        },

                        // "3 of 7" rather than a count or a percentage: the total is
                        // what makes the figure mean anything, and a percentage hides
                        // how much is left to chase.
                        "clearance" =>
                            $"{leaver.ClearanceCompleted} of {leaver.ClearanceTotal}",

                        _ => null,
                    })),
            ],
            Page = rows.Page,
            PageSize = rows.PageSize,
            TotalItems = rows.TotalItems,
        };
    }

    // ── recruitment ─────────────────────────────────────────────────────────

    private async Task<PagedResult<IReadOnlyDictionary<string, string?>>> RecruitmentAsync(
        ReportDataset dataset,
        IReadOnlyDictionary<string, string?>? filters,
        PagedQuery page,
        CancellationToken cancellationToken)
    {
        if (!TryParse<CandidateStage>(Filter(filters, "stage"), out CandidateStage? stage))
        {
            return Empty(page);
        }

        if (!TryParse<CandidateStatus>(
                Filter(filters, "status"), out CandidateStatus? status))
        {
            return Empty(page);
        }

        // A number rather than an enum, so its own parse. An unparseable rating returns
        // no rows rather than every row, like every other filter here: asking for
        // rating "good" and getting the whole pipeline back would be the worst answer
        // available.
        int? rating = null;

        if (Filter(filters, "rating") is string wanted)
        {
            if (!int.TryParse(wanted, CultureInfo.InvariantCulture, out int parsed))
            {
                return Empty(page);
            }

            rating = parsed;
        }

        PagedResult<CandidateDto> rows = await candidates.ListAsync(
            new CandidateQuery
            {
                Stage = stage,
                Status = status,

                // Through the query rather than over the page: filtering after the
                // service paged would leave the rows and the total disagreeing.
                Source = Filter(filters, "source"),
                Rating = rating,

                // Name and role share the service's one search box.
                Search = Filter(filters, "name") ?? Filter(filters, "role"),
                Page = page.Page,
                PageSize = page.PageSize,
            },
            cancellationToken);

        return new PagedResult<IReadOnlyDictionary<string, string?>>
        {
            Items =
            [
                .. rows.Items
                    .Select(candidate => Row(dataset, key => key switch
                    {
                        "name" => candidate.Name,
                        "role" => candidate.VacancyTitle,
                        "stage" => candidate.Stage.ToString(),
                        "status" => candidate.Status.ToString(),
                        "source" => candidate.Source,
                        "rating" => Count(candidate.Rating),
                        "appliedAt" => Day(candidate.AppliedAt),
                        _ => null,
                    })),
            ],
            Page = rows.Page,
            PageSize = rows.PageSize,
            TotalItems = rows.TotalItems,
        };
    }

    // ── employee relations cases ────────────────────────────────────────────

    // One register behind three datasets. The ER case table holds both what employees
    // raise and what is put to them; CaseGroup is the axis that separates those, so the
    // narrower datasets pass a group and the full one passes none.
    //
    // The column keys differ between the three — the grievance report calls the case
    // number "id" and the stage "status" — so each dataset's own declared columns decide
    // what the row carries, and one switch serves all of them.
    private async Task<PagedResult<IReadOnlyDictionary<string, string?>>> CasesAsync(
        ReportDataset dataset,
        CaseGroup? group,
        IReadOnlyDictionary<string, string?>? filters,
        PagedQuery page,
        CancellationToken cancellationToken)
    {
        if (!TryParse<CaseStage>(
                Filter(filters, "stage") ?? Filter(filters, "status"), out CaseStage? stage))
        {
            return Empty(page);
        }

        if (!TryParse<CaseComplaintType>(
                Filter(filters, "type") ?? Filter(filters, "category"),
                out CaseComplaintType? type))
        {
            return Empty(page);
        }

        if (!TryParse<CasePriority>(
                Filter(filters, "priority") ?? Filter(filters, "severity"),
                out CasePriority? priority))
        {
            return Empty(page);
        }

        if (!TryParse<CaseOutcome>(Filter(filters, "outcome"), out CaseOutcome? outcome))
        {
            return Empty(page);
        }

        PagedResult<CaseRowDto> rows = await cases.ListAsync(
            new CaseQuery
            {
                Group = group,
                ComplaintType = type,
                Stage = stage,
                Priority = priority,

                // The case number, under both of the names the two reports give it: the
                // ER register calls it caseNumber and the grievance report calls it id.
                // Same column, same register — so both narrow, or one of them answers a
                // question nobody asked. Neither was read before this.
                //
                // CaseQuery.Search matches the case number and the description, which is
                // what somebody typing a case reference wants and is broader than a
                // column filter implies. Narrower would mean a field of its own.
                Search = Filter(filters, "caseNumber") ?? Filter(filters, "id"),

                // Pushed into the query rather than applied to the page below.
                // CaseQuery has carried this field all along; filtering the materialised
                // page instead dropped rows under a total that still counted them, so
                // "Outcome = Upheld" gave a short page claiming there were more.
                Outcome = outcome,

                Page = page.Page,
                PageSize = page.PageSize,
            },
            cancellationToken);

        return new PagedResult<IReadOnlyDictionary<string, string?>>
        {
            Items =
            [
                .. rows.Items
                    .Select(row => Row(dataset, key => key switch
                    {
                        // The case number under both names: the ER report calls it
                        // caseNumber, the grievance report calls it id, and it is the
                        // thing printed on the file either way.
                        "caseNumber" or "id" => row.CaseNumber,

                        "type" or "category" => row.ComplaintType.ToString(),
                        "employee" => row.SubjectName,
                        "department" => row.SubjectDepartmentName,
                        "stage" or "status" => row.Stage.ToString(),
                        "priority" or "severity" => row.Priority?.ToString(),
                        "confidentiality" => row.ConfidentialityLevel.ToString(),

                        // Whoever owns it, or the investigator when nobody owns it yet.
                        "assignedTo" => row.CaseOwnerName ?? row.InvestigatorName,

                        "dateRaised" or "openedAt" or "date" => Day(row.RaisedOn),
                        "targetDate" => Day(row.TargetResolutionOn),
                        "daysOpen" => Count(row.DaysOpen),
                        "sla" => row.SlaState.ToString(),
                        "outcome" => row.Outcome?.ToString(),
                        "closureDate" => Day(row.OutcomeOn),

                        // Derived rather than stored, like everything else about state
                        // here: an outcome recorded is what closes a case.
                        "isOpen" => row.Outcome is null ? "true" : "false",
                        "isOverdue" => row.SlaState == SlaState.Overdue ? "true" : "false",
                        "hasAppeal" => row.HasAppeal ? "true" : "false",

                        _ => null,
                    })),
            ],
            Page = rows.Page,
            PageSize = rows.PageSize,
            TotalItems = rows.TotalItems,
        };
    }

    // ── assets ──────────────────────────────────────────────────────────────

    private async Task<PagedResult<IReadOnlyDictionary<string, string?>>> AssetsAsync(
        ReportDataset dataset,
        DataScope scope,
        Guid? viewerEmployeeId,
        IReadOnlyDictionary<string, string?>? filters,
        PagedQuery page,
        CancellationToken cancellationToken)
    {
        if (!TryParse<AssetStatus>(Filter(filters, "status"), out AssetStatus? status))
        {
            return Empty(page);
        }

        if (!TryParse<AssetCondition>(
                Filter(filters, "condition"), out AssetCondition? condition))
        {
            return Empty(page);
        }

        PagedResult<AssetDto> rows = await assets.ListAsync(
            new AssetQuery
            {
                Scope = scope,
                ViewerEmployeeId = viewerEmployeeId,
                Category = Filter(filters, "category"),
                Status = status,
                Condition = condition,

                // Tag and holder share the service's search box.
                Search = Filter(filters, "assetTag") ?? Filter(filters, "assignedTo"),
                Page = page.Page,
                PageSize = page.PageSize,
            },
            cancellationToken);

        return new PagedResult<IReadOnlyDictionary<string, string?>>
        {
            Items =
            [
                .. rows.Items.Select(asset => Row(dataset, key => key switch
                {
                    "assetTag" => asset.Tag,
                    "name" => asset.Name,
                    "category" => asset.Category,
                    "serialNumber" => asset.SerialNumber,
                    "condition" => asset.Condition?.ToString(),
                    "assignedTo" => asset.AssignedToName,
                    "assignedDate" => Day(asset.AssignedDate),
                    "status" => asset.Status.ToString(),

                    // Null, not zero, when nobody priced it: an unpriced asset has not
                    // been recorded as worthless, and a total that counts it as zero
                    // understates the replacement cost.
                    "value" => asset.Value is decimal worth ? Amount(worth) : null,

                    _ => null,
                })),
            ],
            Page = rows.Page,
            PageSize = rows.PageSize,
            TotalItems = rows.TotalItems,
        };
    }

    // ── expenses ────────────────────────────────────────────────────────────

    // B35. Claims as a report, narrowed to the ones the caller already sees on
    // GET /expenses/claims — a viewer narrowing rather than a department filter, so a
    // team-scoped manager's expense report covers their team and nobody else's.
    //
    // Every filter this offers is applied in SQL by the claims service, including the
    // claimant's name and the currency, which were added for it. Nothing is narrowed over
    // the built rows: the service pages, and an in-memory filter over a paged read drops
    // rows from a page under a total that still counts them.
    private async Task<PagedResult<IReadOnlyDictionary<string, string?>>> ExpensesAsync(
        ReportDataset dataset,
        DataScope scope,
        Guid? viewerEmployeeId,
        IReadOnlyDictionary<string, string?>? filters,
        PagedQuery page,
        CancellationToken cancellationToken)
    {
        Guid? departmentId = await DepartmentIdAsync(
            Filter(filters, "department"), cancellationToken);

        // A department nobody has is not everybody's claims.
        if (Filter(filters, "department") is not null && departmentId is null)
        {
            return Empty(page);
        }

        if (!TryParse<ExpenseStatus>(Filter(filters, "status"), out ExpenseStatus? status))
        {
            return Empty(page);
        }

        if (!TryParse<ExpenseCategory>(
                Filter(filters, "category"), out ExpenseCategory? category))
        {
            return Empty(page);
        }

        // Three ways to narrow the date, and they compose.
        //
        // incurredOn is an exact day, as on the employees dataset: the column is headed
        // "Date Incurred" and means a day. incurredFrom and incurredTo are the two ends
        // of a range, either one on its own or both — "everything since April" and
        // "April to June" are both questions somebody asks of an expense report.
        DateOnly? incurredOn = Date(Filter(filters, "incurredOn"));
        DateOnly? incurredFrom = Date(Filter(filters, "incurredFrom"));
        DateOnly? incurredTo = Date(Filter(filters, "incurredTo"));

        // A date nobody can parse empties the report rather than widening it. Silently
        // ignoring it would answer a different question from the one asked.
        if ((Filter(filters, "incurredOn") is not null && incurredOn is null)
            || (Filter(filters, "incurredFrom") is not null && incurredFrom is null)
            || (Filter(filters, "incurredTo") is not null && incurredTo is null))
        {
            return Empty(page);
        }

        // The narrowest of what was asked. An exact day given beside a range means that
        // day, and only if the range contains it.
        DateOnly? from = incurredOn is null ? incurredFrom
            : incurredFrom is null ? incurredOn
            : incurredOn > incurredFrom ? incurredOn : incurredFrom;

        DateOnly? to = incurredOn is null ? incurredTo
            : incurredTo is null ? incurredOn
            : incurredOn < incurredTo ? incurredOn : incurredTo;

        if (from is DateOnly start && to is DateOnly end && start > end)
        {
            return Empty(page);
        }

        PagedResult<ExpenseClaimDto> rows = await expenses.ListAsync(
            new ExpenseQuery
            {
                DepartmentId = departmentId,
                Status = status,
                Category = category,
                Currency = Filter(filters, "currency"),
                Search = Filter(filters, "employee"),
                From = from,
                To = to,
                Page = page.Page,
                PageSize = page.PageSize,
            },
            Viewer.Of(scope, viewerEmployeeId),
            cancellationToken);

        return new PagedResult<IReadOnlyDictionary<string, string?>>
        {
            Items =
            [
                .. rows.Items.Select(claim => Row(dataset, key => key switch
                {
                    "employee" => claim.EmployeeName,
                    "department" => claim.DepartmentName,

                    // Empty on a draft: the reference is issued at submission, and
                    // inventing one here would put a number on a claim nobody has seen.
                    "reference" => claim.Reference,
                    "title" => claim.Title,
                    "category" => claim.Category.ToString(),
                    "merchant" => claim.Merchant,
                    "amount" => Amount(claim.Amount),
                    "currency" => claim.Currency,
                    "incurredOn" => Day(claim.IncurredOn),
                    "status" => claim.Status.ToString(),
                    "submittedOn" => Day(claim.SubmittedAt),
                    "reimbursedOn" => Day(claim.ReimbursedAt),

                    _ => null,
                })),
            ],
            Page = rows.Page,
            PageSize = rows.PageSize,
            TotalItems = rows.TotalItems,
        };
    }

    // ── shared ──────────────────────────────────────────────────────────────

    // Only the columns asked for, in the order asked. Building every column and letting
    // the client pick would put a phone number in a payload somebody deliberately left
    // out of their report.
    // ── document acknowledgement ────────────────────────────────────────────

    // Who has agreed to each policy, and who has not.
    //
    // The second half is the whole point and the reason this cannot be built from the
    // acknowledgement table alone: that table only holds the people who did. An
    // outstanding row exists for somebody who has done nothing, so the rows come from
    // the assignment — the document says who it is for — and the acknowledgements are
    // joined onto that.
    //
    // Three ways a document is assigned, and all three have to be expanded:
    // Global is everybody, Department is everybody posted to the named ones, and
    // Specific is whoever it was shared with. A report that read only the shares would
    // show the staff handbook as assigned to nobody.
    private async Task<PagedResult<IReadOnlyDictionary<string, string?>>> AcknowledgementsAsync(
        ReportDataset dataset,
        DataScope scope,
        Guid? viewerEmployeeId,
        IReadOnlyDictionary<string, string?>? filters,
        PagedQuery page,
        CancellationToken cancellationToken)
    {
        Guid? departmentId = await DepartmentIdAsync(
            Filter(filters, "department"), cancellationToken);

        if (Filter(filters, "department") is not null && departmentId is null)
        {
            return Empty(page);
        }

        // Archived is deliberate and permanent, trashed is a mistake somebody may want
        // back. Neither is something to chase people about.
        var documents = await dbContext.HrDocuments
            .AsNoTracking()
            .Where(document => document.RequiresAcknowledgement
                && !document.IsArchived
                && document.TrashedAt == null)
            .Select(document => new
            {
                document.Id,
                document.Name,
                document.Assignment,
                document.AssignedDepartmentIds,
                document.CreatedAt,
            })
            .ToListAsync(cancellationToken);

        if (documents.Count == 0)
        {
            return Empty(page);
        }

        List<Guid> documentIds = [.. documents.Select(document => document.Id)];

        // An acknowledgement is against a version, not the document, so that one which
        // survived a reupload cannot let a company claim their staff agreed to a policy
        // none of them has seen. The current version is the highest number, and
        // agreeing to version 2 is not agreeing to version 3 — so anyone whose
        // acknowledgement is against an older one reads as outstanding, which is
        // exactly right: they have not seen what is in force.
        Dictionary<Guid, int> current = await dbContext.DocumentVersions
            .AsNoTracking()
            .Where(version => documentIds.Contains(version.DocumentId))
            .GroupBy(version => version.DocumentId)
            .Select(group => new { DocumentId = group.Key, Version = group.Max(row => row.Version) })
            .ToDictionaryAsync(row => row.DocumentId, row => row.Version, cancellationToken);

        var acknowledgements = await dbContext.DocumentAcknowledgements
            .AsNoTracking()
            .Where(acknowledgement => documentIds.Contains(acknowledgement.DocumentId))
            .Join(
                dbContext.DocumentVersions.AsNoTracking(),
                acknowledgement => acknowledgement.VersionId,
                version => version.Id,
                (acknowledgement, version) => new
                {
                    acknowledgement.DocumentId,
                    acknowledgement.EmployeeId,
                    acknowledgement.AcknowledgedAt,
                    version.Version,
                })
            .ToListAsync(cancellationToken);

        Dictionary<(Guid Document, Guid Employee), DateTimeOffset> agreed = [];

        foreach (var acknowledgement in acknowledgements)
        {
            // Only against the version in force. An older one is not an agreement to
            // what the policy says now.
            if (current.GetValueOrDefault(acknowledgement.DocumentId) != acknowledgement.Version)
            {
                continue;
            }

            agreed[(acknowledgement.DocumentId, acknowledgement.EmployeeId)] =
                acknowledgement.AcknowledgedAt;
        }

        List<DocumentShare> shares = await dbContext.DocumentShares
            .AsNoTracking()
            .Where(share => documentIds.Contains(share.DocumentId))
            .ToListAsync(cancellationToken);

        // The people this report may name, narrowed the same way every other register
        // narrows — a department-scoped HR user chasing a global policy gets their own
        // departments, not the company.
        IQueryable<Employee> people = dbContext.Employees
            .AsNoTracking()
            .Where(employee => EmployeeLifecycle.InPost.Contains(employee.Status));

        Viewer viewer = Viewer.Of(scope, viewerEmployeeId);

        if (!viewer.ReachesEveryone)
        {
            IQueryable<Guid> reachable = reach.IdsOf(viewer);
            people = people.Where(employee => reachable.Contains(employee.Id));
        }

        if (departmentId is Guid department)
        {
            people = people.Where(employee => employee.DepartmentId == department);
        }

        var staff = await people
            .Select(employee => new
            {
                employee.Id,
                employee.FirstName,
                employee.LastName,
                employee.EmployeeNumber,
                employee.DepartmentId,

                // Joined rather than read off a navigation, because Employee holds the
                // id alone.
                DepartmentName = dbContext.Departments
                    .Where(department => department.Id == employee.DepartmentId)
                    .Select(department => department.Name)
                    .FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);

        List<IReadOnlyDictionary<string, string?>> rows = [];

        foreach (var document in documents.OrderBy(document => document.Name))
        {
            HashSet<Guid> sharedWith =
            [
                .. shares
                    .Where(share => share.DocumentId == document.Id)
                    .Select(share => share.EmployeeId),
            ];

            foreach (var person in staff.OrderBy(person => person.LastName))
            {
                bool assigned = document.Assignment switch
                {
                    AssignmentScope.Global => true,

                    AssignmentScope.Department => person.DepartmentId is Guid theirs
                        && document.AssignedDepartmentIds.Contains(theirs),

                    // Shares, plus anybody who has already acknowledged it. The second
                    // half matters: a share can be withdrawn, and dropping the row
                    // would erase the evidence that somebody agreed.
                    _ => sharedWith.Contains(person.Id)
                        || agreed.ContainsKey((document.Id, person.Id)),
                };

                if (!assigned)
                {
                    continue;
                }

                DateTimeOffset? acknowledgedAt =
                    agreed.TryGetValue((document.Id, person.Id), out DateTimeOffset at)
                        ? at
                        : null;

                // When it reached them. A share has its own date; a global or
                // departmental policy has no per-person assignment, so it is the
                // document's own date — which is what the screen does too.
                DateTimeOffset assignedOn = shares
                    .Where(share => share.DocumentId == document.Id
                        && share.EmployeeId == person.Id)
                    .Select(share => (DateTimeOffset?)share.SharedAt)
                    .FirstOrDefault() ?? document.CreatedAt;

                rows.Add(Row(dataset, key => key switch
                {
                    "document" => document.Name,
                    "employeeNumber" => person.EmployeeNumber,
                    "employee" => $"{person.FirstName} {person.LastName}".Trim(),
                    "department" => person.DepartmentName,
                    "assignedOn" => Day(assignedOn),
                    "status" => acknowledgedAt is null ? "Outstanding" : "Acknowledged",
                    "acknowledgedOn" => Day(acknowledgedAt),
                    _ => null,
                }));
            }
        }

        return Page(
            rows,
            page,
            Narrow(
                ("document", Filter(filters, "document")),
                ("status", Filter(filters, "status"))));
    }

    private static IReadOnlyDictionary<string, string?> Row(
        ReportDataset dataset,
        Func<string, string?> read)
    {
        Dictionary<string, string?> row = new(StringComparer.Ordinal);

        foreach (ReportColumn column in dataset.Columns)
        {
            // A filter-only column is one end of a range, not a cell. Asking the
            // provider for its value would put "incurredFrom" on every row.
            if (column.FilterOnly)
            {
                continue;
            }

            row[column.Key] = read(column.Key);
        }

        return row;
    }

    // Filters the module's own query cannot express, as a predicate over the built row.
    //
    // Only sound where the read above it was unpaged: Page applies this before it slices,
    // so the page and the total agree. Over a paged read it would drop rows from a page
    // under a count that still included them — which is how the ER register's outcome
    // filter used to behave.
    //
    // Exact and case-insensitive, matching the filters the services apply in SQL. A
    // contains would make "L5" match "L50", and these are grades and codes rather than
    // names somebody half-remembers.
    private static Func<IReadOnlyDictionary<string, string?>, bool>? Narrow(
        params (string Key, string? Value)[] wanted)
    {
        (string Key, string Value)[] active =
        [
            .. wanted
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
                .Select(pair => (pair.Key, Value: pair.Value!.Trim())),
        ];

        if (active.Length == 0)
        {
            return null;
        }

        // A row with nothing recorded in the column does not match a filter asking for
        // something, rather than matching everything — GetValueOrDefault gives null and
        // null equals no value anybody asked for.
        return row => active.All(pair => string.Equals(
            row.GetValueOrDefault(pair.Key), pair.Value, StringComparison.OrdinalIgnoreCase));
    }

    // These four delegate to ReportFilterReading rather than holding their own copy.
    // There are now two readers of the same filter map — the rows and the totals — and a
    // summary that resolved "department = Engineering" differently from the grid beneath
    // it would put a figure above a table that contradicts it.
    private static string? Filter(IReadOnlyDictionary<string, string?>? filters, string key) =>
        ReportFilterReading.Value(filters, key);

    private static bool TryParse<T>(string? value, out T? parsed) where T : struct, Enum =>
        ReportFilterReading.TryParse(value, out parsed);

    private static DateOnly? Date(string? value) => ReportFilterReading.Day(value);

    private Task<Guid?> DepartmentIdAsync(string? name, CancellationToken cancellationToken) =>
        lookups.DepartmentIdAsync(name, cancellationToken);

    private Task<Guid?> LeaveTypeIdAsync(string? name, CancellationToken cancellationToken) =>
        lookups.LeaveTypeIdAsync(name, cancellationToken);

    private static string Day(DateOnly? value) =>
        value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty;

    // An instant read as a day. A Date column carries yyyy-MM-dd whatever the source
    // type, so a grid and a CSV do not have to tell the two apart.
    private static string Day(DateTimeOffset? value) =>
        value is DateTimeOffset at
            ? DateOnly.FromDateTime(at.UtcDateTime).ToString(
                "yyyy-MM-dd", CultureInfo.InvariantCulture)
            : string.Empty;

    // The wall-clock time, not the instant: a column headed "Clock In" wants 08:57, and
    // the offset is noise in a spreadsheet.
    private static string Clock(DateTimeOffset? value) =>
        value?.ToString("HH:mm", CultureInfo.InvariantCulture) ?? string.Empty;

    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);

    // Empty, not "0", for a figure nobody has given. A rating averaged as zero would
    // drag a department's score down for being incomplete rather than poor.
    private static string Count(int? value) =>
        value is int number ? Count(number) : string.Empty;

    private static string Amount(decimal value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture);

    private static PagedResult<IReadOnlyDictionary<string, string?>> Empty(PagedQuery page) =>
        PagedResult<IReadOnlyDictionary<string, string?>>.Empty(page.Page, page.PageSize);

    // Pages an unpaged set, optionally narrowing first.
    private static PagedResult<IReadOnlyDictionary<string, string?>> Page(
        IEnumerable<IReadOnlyDictionary<string, string?>> rows,
        PagedQuery page,
        Func<IReadOnlyDictionary<string, string?>, bool>? narrow)
    {
        List<IReadOnlyDictionary<string, string?>> all =
            [.. narrow is null ? rows : rows.Where(narrow)];

        return new PagedResult<IReadOnlyDictionary<string, string?>>
        {
            Items = [.. all.Skip(page.Skip).Take(page.PageSize)],
            Page = page.Page,
            PageSize = page.PageSize,
            TotalItems = all.Count,
        };
    }
}
