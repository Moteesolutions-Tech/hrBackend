using Microsoft.EntityFrameworkCore;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Common;

// Every name a kind of employment goes by in one company: the built-in kind itself, and
// each configured type's id and name, because the workflow builder's dropdown stores the
// id and a company may have renamed the type on top of that.
//
// All of them, rather than whichever one the builder happens to send today. A workflow's
// employment-type column is free text written by a screen, and a comparison that knew
// only one spelling left every employment-type workflow inert with nothing to show for it.
//
// Shared because two callers ask it of the same tables: the trigger, deciding which
// workflow a hire runs, and apply-to-open, deciding which of the people already underway
// a newly written workflow covers. Two copies of this would drift into two answers.
internal static class EmploymentTypeNames
{
    public static async Task<IReadOnlyCollection<string>> ForAsync(
        MoteeDbContext dbContext,
        EmploymentType? employmentType,
        CancellationToken cancellationToken)
    {
        if (employmentType is not EmploymentType kind)
        {
            return [];
        }

        List<string> names = [kind.ToString()];

        List<Configured> configured = await dbContext.EmploymentTypeConfigs
            .AsNoTracking()
            .Where(type => type.Kind == kind)
            .Select(type => new Configured(type.Id, type.Name))
            .ToListAsync(cancellationToken);

        foreach (Configured type in configured)
        {
            names.Add(type.Id.ToString());

            if (!string.IsNullOrWhiteSpace(type.Name))
            {
                names.Add(type.Name);
            }
        }

        return names;
    }

    private sealed record Configured(Guid Id, string Name);
}
