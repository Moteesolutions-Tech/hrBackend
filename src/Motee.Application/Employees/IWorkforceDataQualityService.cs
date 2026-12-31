using Motee.Domain.Employees;

namespace Motee.Application.Employees;

// How complete and audit-ready the company's employee records are.
//
// The dashboard tile read this in the browser, scoring whatever employees happened to
// be loaded — so a company with four hundred people saw an average computed from a
// page's worth of them, and "profiles below target" counted only the ones on screen.
public interface IWorkforceDataQualityService
{
    // Narrowed to who the reader can reach. The least complete profiles are named and
    // linked, so this is a list of people — it can be no broader than the register.
    Task<DataQualityDto> SummaryAsync(
        Motee.Domain.Authorization.Viewer viewer,
        int lowest = 10,
        CancellationToken cancellationToken = default);

    // One profile, for the completion card on somebody's own record.
    Task<ProfileCompletionDto?> ForAsync(
        Guid employeeId,
        Motee.Domain.Authorization.Viewer viewer,
        CancellationToken cancellationToken = default);
}

public sealed record DataQualityDto
{
    public required DataQualitySummaryDto Summary { get; init; }

    // Least complete first, capped at what the caller asked for. The tile shows three;
    // a fuller list is a report rather than a dashboard.
    public required IReadOnlyList<EmployeeCompletionRowDto> Rows { get; init; }
}

public sealed record DataQualitySummaryDto
{
    // Current employees, which excludes leavers and soft-deleted records. Counting a
    // leaver's unfinished profile would make the figure worse every time somebody left.
    public required int Profiles { get; init; }

    public required int AverageCompletion { get; init; }

    public required int BelowTarget { get; init; }

    // Profiles short of a document rather than short of data. Chasing a scan is
    // different work from typing in a phone number.
    public required int MissingDocuments { get; init; }

    // Served rather than hardcoded in the client, so the label under the number and the
    // count above it cannot disagree.
    public required int Target { get; init; }
}

public sealed record EmployeeCompletionRowDto
{
    public required Guid EmployeeId { get; init; }

    public required string FullName { get; init; }

    public string? JobTitle { get; init; }

    public string? DepartmentName { get; init; }

    public required ProfileCompletionDto Completion { get; init; }
}

public sealed record ProfileCompletionDto
{
    public required int Score { get; init; }

    public required IReadOnlyList<ProfileCompletionCheck> Checks { get; init; }

    public required IReadOnlyList<ProfileCompletionCheck> Missing { get; init; }
}
