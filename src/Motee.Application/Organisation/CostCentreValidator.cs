using FluentValidation;
using Motee.Domain.Organisation;

namespace Motee.Application.Organisation;

public sealed class CostCentreValidator : AbstractValidator<CostCentreRequest>
{
    public CostCentreValidator()
    {
        ClassLevelCascadeMode = CascadeMode.Continue;
        RuleLevelCascadeMode = CascadeMode.Stop;

        // Required, unlike a business unit's code: the code is the whole record. A cost
        // centre without one is a name nobody can book against.
        RuleFor(request => request.Code)
            .NotEmpty().WithMessage("Cost centre code is required.")
            .MaximumLength(CostCentres.LongestCode)
            .Matches("^[A-Za-z0-9-]+$")
            .WithMessage("Cost centre code may contain only letters, numbers and hyphens.");

        RuleFor(request => request.Name)
            .NotEmpty().WithMessage("Cost centre name is required.")
            .MaximumLength(CostCentres.LongestName);

        RuleFor(request => request.BusinessUnit)
            .MaximumLength(CostCentres.LongestBusinessUnit);
    }
}
