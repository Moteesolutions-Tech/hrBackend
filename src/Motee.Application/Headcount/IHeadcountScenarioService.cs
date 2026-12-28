using Motee.Domain.Headcount;

namespace Motee.Application.Headcount;

// Storage for headcount what-ifs. List, save, edit, delete — and nothing that
// touches the live plan, because a scenario that could write back would stop
// being a scenario.
public interface IHeadcountScenarioService
{
    // Newest first. The screen lists them in the order it is given.
    Task<IReadOnlyList<ScenarioDto>> ListAsync(CancellationToken cancellationToken = default);

    Task<ScenarioResult> SaveAsync(
        ScenarioRequest request,
        CancellationToken cancellationToken = default);

    Task<ScenarioResult> UpdateAsync(
        Guid id,
        ScenarioRequest request,
        CancellationToken cancellationToken = default);

    Task<ScenarioOutcome> DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}

public sealed record ScenarioRequest
{
    public required string Name { get; init; }

    public string? Description { get; init; }

    // "Q3 2026" or "FY 2026".
    public required string BasePeriod { get; init; }

    // Replaced whole on an edit. A department left out is a department no
    // longer adjusted — a patch would make removal indistinguishable from
    // omission.
    public IReadOnlyList<ScenarioAdjustmentRequest> Adjustments { get; init; } = [];
}

public sealed record ScenarioAdjustmentRequest
{
    // The department by id. A scenario keyed on the department's name stops
    // projecting the day somebody renames it.
    public required Guid DepartmentId { get; init; }

    public required int HeadcountChange { get; init; }

    public required decimal AttritionRate { get; init; }

    public decimal? CostPerHire { get; init; }
}

public sealed record ScenarioDto
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public required string BasePeriod { get; init; }

    public required IReadOnlyList<ScenarioAdjustmentDto> Adjustments { get; init; }

    // Who built it, by name. A planning assumption is somebody's, and one with
    // no author is one nobody can be asked about. Null only where the account
    // that saved it has since left the company.
    public string? CreatedBy { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }
}

public sealed record ScenarioAdjustmentDto
{
    public required Guid DepartmentId { get; init; }

    // Beside the id, so the screen can render a scenario without joining it
    // back to the plan board.
    public required string DepartmentName { get; init; }

    public required int HeadcountChange { get; init; }

    public required decimal AttritionRate { get; init; }

    public decimal? CostPerHire { get; init; }
}

public enum ScenarioOutcome
{
    Succeeded,
    NotFound,
    Refused,
}

public sealed record ScenarioResult
{
    public required ScenarioOutcome Outcome { get; init; }

    public ScenarioRefusal Refusal { get; init; } = ScenarioRefusal.None;

    public ScenarioDto? Scenario { get; init; }

    public bool Succeeded => Outcome == ScenarioOutcome.Succeeded;

    public static ScenarioResult NotFound() => new() { Outcome = ScenarioOutcome.NotFound };

    public static ScenarioResult Refused(ScenarioRefusal refusal) =>
        new() { Outcome = ScenarioOutcome.Refused, Refusal = refusal };

    public static ScenarioResult Ok(ScenarioDto scenario) =>
        new() { Outcome = ScenarioOutcome.Succeeded, Scenario = scenario };
}
