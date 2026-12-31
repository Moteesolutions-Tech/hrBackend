namespace Motee.Application.Organisation;

// The codes Finance books spend against.
//
// Maintained centrally and picked from a dropdown, because the free-text
// CostCentreCode on a workforce request, a project and a vacancy means a typo books
// the cost nowhere and nothing catches it.
public interface ICostCentreService
{
    // Includes inactive centres: the maintenance screen has to show what it is being
    // asked to reactivate. Callers filling a picker take the active ones.
    Task<IReadOnlyList<CostCentreDto>> ListAsync(CancellationToken cancellationToken = default);

    Task<CostCentreDto?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    Task<CostCentreResult> CreateAsync(
        CostCentreRequest request,
        CancellationToken cancellationToken = default);

    Task<CostCentreResult> UpdateAsync(
        Guid id,
        CostCentreRequest request,
        CancellationToken cancellationToken = default);

    Task<CostCentreOutcome> DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}

public enum CostCentreOutcome
{
    Succeeded,
    NotFound,
    DuplicateCode,

    // The department named on the request does not exist for this tenant.
    DepartmentNotFound,

    // Spend is already booked against this code. Deleting would leave a workforce
    // request, project or vacancy pointing at a code that resolves to nothing, and the
    // record itself carries no copy of the name. The tenant deactivates instead.
    InUse,
}

public sealed record CostCentreRequest
{
    public required string Code { get; init; }

    public required string Name { get; init; }

    public string? BusinessUnit { get; init; }

    public Guid? DepartmentId { get; init; }

    public bool IsActive { get; init; } = true;
}

public sealed record CostCentreResult
{
    public required CostCentreOutcome Outcome { get; init; }

    public CostCentreDto? CostCentre { get; init; }

    public bool Succeeded => Outcome == CostCentreOutcome.Succeeded;

    public static CostCentreResult Failed(CostCentreOutcome outcome) => new() { Outcome = outcome };

    public static CostCentreResult Ok(CostCentreDto centre) =>
        new() { Outcome = CostCentreOutcome.Succeeded, CostCentre = centre };
}

public sealed record CostCentreDto
{
    public required Guid Id { get; init; }

    public required string Code { get; init; }

    public required string Name { get; init; }

    public string? BusinessUnit { get; init; }

    public Guid? DepartmentId { get; init; }

    // Resolved for the list, so the screen does not have to join departments itself to
    // print one column.
    public string? DepartmentName { get; init; }

    public required bool IsActive { get; init; }

    // How many records already book against this code. The maintenance screen uses it
    // to say why a centre cannot be deleted before the attempt is made.
    public required int UsageCount { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }
}
