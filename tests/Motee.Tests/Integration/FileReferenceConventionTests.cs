using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Motee.Domain.Files;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// The convention the orphaned-file sweep stands on.
//
// TrashSweepJob finds what references a stored file by asking the database's own
// catalogue for columns named *file_id, rather than keeping a list of them. That is what
// makes it survive a new module: a hand-kept list would go stale, and the first module
// added after it was written would have its attachments deleted out from under it a month
// later, silently.
//
// The cost of asking the catalogue is that the naming has to hold. This is the test that
// says so. A column that points at a stored file and is not named for it would be
// invisible to the sweep, and everything it holds would be reaped as unreferenced.
//
// If this fails: either rename the property so it ends in FileId, or — if it genuinely is
// not a stored-file reference — add it to the exceptions below with a note saying what it
// is instead.
//
// What this test does NOT cover, and once wrongly appeared to: a file id held inside
// jsonb. It walks the model's properties, and a jsonb collection or record is one
// serialised property, so the Guids inside it are not properties here and never come into
// view. Six references live that way — receipts on an expense claim, documents on a
// sickness record, a P45 scan, an answer to an application question, a pending change
// request's payload, a half-finished joiner pack — and the first version of the sweep
// deleted all six as unreferenced. They are covered by the sweep's second pass, which
// scans every jsonb column for anything uuid-shaped, and by TrashSweepJobTests. Adding a
// seventh needs nothing here; the scan is shape-agnostic on purpose.
[Collection(PostgresCollection.Name)]
public class FileReferenceConventionTests(PostgresFixture fixture)
{
    // Properties whose name says "file" but which do not hold a stored file's id.
    //
    // Empty today, and kept so the failure above has somewhere to send you other than
    // weakening the rule.
    private static readonly HashSet<string> NotStoredFiles = [];

    [SkippableFact]
    public void EveryStoredFileReferenceIsNamedForOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        using MoteeDbContext context = fixture.CreateContext();

        List<string> broken = [];

        foreach (IEntityType entity in context.Model.GetEntityTypes())
        {
            // The stored_files table itself. Its own primary key is the thing being
            // referenced, not a reference to it.
            if (entity.ClrType == typeof(StoredFile))
            {
                continue;
            }

            foreach (IProperty property in entity.GetProperties())
            {
                if (property.ClrType != typeof(Guid) && property.ClrType != typeof(Guid?))
                {
                    continue;
                }

                string name = property.Name;

                // Reads as a file reference — "Attachment", "Evidence", "Signature",
                // "Document", "Cv" all appear as prefixes today — but the only part the
                // sweep can see is the ending.
                if (!name.Contains("File", StringComparison.Ordinal)
                    || name.EndsWith("FileId", StringComparison.Ordinal)
                    || NotStoredFiles.Contains($"{entity.ClrType.Name}.{name}"))
                {
                    continue;
                }

                broken.Add($"{entity.ClrType.Name}.{name}");
            }
        }

        Assert.True(
            broken.Count == 0,
            "These look like stored-file references the sweep cannot see, because their "
            + "names do not end in FileId: " + string.Join(", ", broken));
    }

    // The other half: the catalogue query has to actually find them. A naming convention
    // the sweep agrees with in principle and misses in SQL is no convention at all.
    [SkippableFact]
    public async Task TheCatalogueFindsTheColumnsTheModelDeclares()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using MoteeDbContext context = fixture.CreateContext();

        HashSet<string> declared = [.. context.Model.GetEntityTypes()
            .Where(entity => entity.ClrType != typeof(StoredFile))
            .SelectMany(entity => entity.GetProperties()
                .Where(property =>
                    property.Name.EndsWith("FileId", StringComparison.Ordinal))
                .Select(property =>
                    $"{entity.GetTableName()}.{property.GetColumnName()}"))];

        Assert.NotEmpty(declared);

        // Every uuid column in this database whose name the sweep's pattern matches.
        List<string> found = await context.Database
            .SqlQuery<string>(
                $"""
                 SELECT table_name || '.' || column_name AS "Value"
                 FROM information_schema.columns
                 WHERE table_schema = 'public'
                   AND table_name <> 'stored_files'
                   AND column_name LIKE '%file\_id'
                   AND data_type = 'uuid'
                 """)
            .ToListAsync();

        // Every uuid column in this database at all, so the comparison can be narrowed to
        // the tables that are actually here. The test database is applied by hand, so a
        // table from a schema file nobody has run here is absent — a fact about the
        // fixture rather than about the convention.
        List<string> present = await context.Database
            .SqlQuery<string>(
                $"""
                 SELECT table_name || '.' || column_name AS "Value"
                 FROM information_schema.columns
                 WHERE table_schema = 'public' AND data_type = 'uuid'
                 """)
            .ToListAsync();

        List<string> missed = [.. declared
            .Where(column => present.Contains(column) && !found.Contains(column))
            .Order()];

        Assert.True(
            missed.Count == 0,
            "The model declares these file columns in a shape the sweep's query does not "
            + "match: " + string.Join(", ", missed));

        // And the pattern is finding something, rather than quietly matching nothing.
        Assert.NotEmpty(found);
    }
}
