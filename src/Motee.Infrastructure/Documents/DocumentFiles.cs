using Microsoft.EntityFrameworkCore;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Documents;

// What happens to the bytes when a document's rows are destroyed.
//
// Deleting a document removes its versions by cascade, and those version rows were what
// pointed at the stored file — so the file is released and the nightly sweep collects it.
// That worked until files gained a second way of being reachable: an owner.
//
// My Documents uploads with purpose employeeDocument AND the employee's own id as the
// owner, then files it as a document. One file, reachable two ways. Destroying the
// document took away the version row and left the owner, so the sweep spared the file for
// ever — and HR's Documents tab, which lists by purpose and owner, went on showing a
// document the employee had been told was permanently deleted.
//
// So the owner is given up at the same moment the versions are. After this the file is
// reachable by nothing, which hands it back to the ordinary orphan rule — including its
// check that no column and no jsonb document still cites it, so a file that is also an
// approval attachment survives on that reference rather than on this one.
//
// Not a hard delete here on purpose. Whether anything else still cites a file is the
// sweep's question and it already answers it across the whole schema; asking it a second
// time in this layer would be a second answer to maintain.
// Public, unlike the services around it, because the nightly purge lives in the API's job
// assembly and destroys document rows too. The alternative was a second copy of this rule
// over there, and a rule with two copies is a rule with two behaviours.
public static class DocumentFiles
{
    // Call before the documents are removed, while their versions still exist.
    public static async Task ReleaseAsync(
        MoteeDbContext dbContext,
        IReadOnlyList<Guid> documentIds,
        CancellationToken cancellationToken = default)
    {
        if (documentIds.Count == 0)
        {
            return;
        }

        List<Guid> fileIds = await dbContext.DocumentVersions
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(version => documentIds.Contains(version.DocumentId))
            .Select(version => version.StoredFileId)
            .Distinct()
            .ToListAsync(cancellationToken);

        if (fileIds.Count == 0)
        {
            return;
        }

        await dbContext.StoredFiles
            .IgnoreQueryFilters()
            .Where(file => fileIds.Contains(file.Id) && file.OwnerId != null)
            .ExecuteUpdateAsync(
                file => file.SetProperty(row => row.OwnerId, (Guid?)null),
                cancellationToken);
    }
}
