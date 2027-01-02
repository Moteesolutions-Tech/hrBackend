namespace Motee.Application.Relations;

// Tells case owners that their case has run past its target date.
//
// Separate from IErCaseService, which answers requests and narrows everything it returns
// to what the caller may see. This runs for nobody: it is the nightly sweep, deciding
// who to tell about a record rather than what a person may read, so a viewer would be
// the wrong question and Viewer.Everything the wrong answer to give it.
//
// An interface at all only because the sweep job lives in the API assembly and the
// wording of the notice lives with the other case notices, in infrastructure. One copy
// of "how this reads" is worth the indirection — the alternative is the same sentence in
// two places, which is how a notice ends up saying two different things.
public interface ICaseOverdueSweep
{
    // How many people were told. Raising the same notice twice about the same case does
    // nothing the second time, so this is new notices rather than overdue cases — which
    // is the figure worth logging.
    Task<int> SweepAsync(Guid tenantId, CancellationToken cancellationToken = default);
}
