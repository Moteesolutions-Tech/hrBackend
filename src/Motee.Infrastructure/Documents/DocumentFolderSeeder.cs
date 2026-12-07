using Motee.Domain.Documents;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Documents;

// The folders the product itself files into.
//
// System folders, so none of them can be deleted: screens reach these by purpose, and
// FolderType's own comment records why — a company that deleted Contracts would find the
// contracts tab empty with nothing to explain it. Renaming stays allowed, which is the
// part companies actually want.
//
// Only four. The client also draws Archive, Shared and Trash, and those are views rather
// than rows anything files into: trashing a document sets HrDocument.TrashedAt, it does
// not move the row into a folder. Seeding them would create three folders that fill up
// with nothing and can never be removed.
//
// Before this, ContractService created Contracts on first use and nothing created the
// rest, so a new company's documents screen opened on an empty sidebar.
internal sealed class DocumentFolderSeeder(MoteeDbContext dbContext, TimeProvider timeProvider)
{
    // Kept in step with ContractService.ContractsFolderAsync, which looks this up by
    // name. It finds the seeded one rather than making a second.
    public const string Contracts = "Contracts";

    public void Seed(Guid tenantId)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        Guid rootId = Guid.NewGuid();

        // Set explicitly: registration runs before any tenant is current, so the
        // context has nothing to stamp these from.
        dbContext.DocumentFolders.Add(new DocumentFolder
        {
            Id = rootId,
            TenantId = tenantId,
            Name = "Company Documents",
            Type = FolderType.System,
            ParentId = null,

            // No owner and no creator. These belong to the company rather than to
            // whoever happened to sign it up, and OwnerEmployeeId is for a personal
            // drawer — which the owner, having no employee record, could not hold.
            OwnerEmployeeId = null,
            CreatedByUserId = null,
            CreatedAt = now,
        });

        foreach (string name in (string[])["Policies", Contracts, "Certificates"])
        {
            dbContext.DocumentFolders.Add(new DocumentFolder
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Name = name,
                Type = FolderType.System,
                ParentId = rootId,
                CreatedAt = now,
            });
        }
    }
}
