using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Motee.Domain.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests;

// The schema is applied by hand, not by EF migrations. This emits the DDL for the
// current model so it can be run against a fresh database, and fails if the model
// ever drifts from snake_case naming.
file sealed class NoTenant : Motee.Application.Tenancy.ICurrentTenant
{
    public Guid? TenantId => null;
}

public partial class SchemaScriptTests
{
    private const string OutputPath = "schema.generated.sql";

    private static MoteeDbContext BuildContext()
    {
        DbContextOptions<MoteeDbContext> options = new DbContextOptionsBuilder<MoteeDbContext>()
            .UseNpgsql("Host=localhost;Database=unused")
            .UseSnakeCaseNamingConvention()
            .Options;

        return new MoteeDbContext(options, new NoTenant());
    }

    [Fact]
    public void EmitCreateScript()
    {
        using MoteeDbContext context = BuildContext();

        // No reference data any more. Access levels are seeded per tenant at
        // registration, not shipped with the schema, so the script is pure DDL.
        string script = Idempotent(context.Database.GenerateCreateScript());

        File.WriteAllText(OutputPath, script);

        Assert.Contains("CREATE TABLE IF NOT EXISTS tenants", script, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS users", script, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS access_levels", script, StringComparison.Ordinal);

        // Identity's role tables are gone with the roles themselves.
        Assert.DoesNotContain("CREATE TABLE IF NOT EXISTS roles", script, StringComparison.Ordinal);

        // Every statement has to be re-runnable, or applying the schema twice leaves
        // a half-migrated database — which is what happens in practice, because
        // nobody knows whether it was applied already.
        Assert.DoesNotMatch(Unguarded, script);
    }

    // Anchored at the start of a line, so the first statement in the file is caught
    // too — it has no newline in front of it.
    [GeneratedRegex(@"^CREATE (TABLE|(UNIQUE )?INDEX) (?!IF NOT EXISTS)", RegexOptions.Multiline)]
    private static partial Regex UnguardedCreate();

    private static Regex Unguarded => UnguardedCreate();

    // EF emits bare CREATE statements. Foreign keys and primary keys are inline in
    // the CREATE TABLE, so guarding tables and indexes covers the whole script.
    private static string Idempotent(string script) =>
        UnguardedCreate().Replace(script, match => $"{match.Value}IF NOT EXISTS ");

    // Postgres folds unquoted identifiers to lower case, so anything that survives
    // in double quotes is a name the model failed to snake_case — including raw SQL
    // such as index filters, which no convention rewrites.
    [Fact]
    public void ScriptContainsNoQuotedIdentifiers()
    {
        using MoteeDbContext context = BuildContext();

        string script = context.Database.GenerateCreateScript();

        List<string> quoted = System.Text.RegularExpressions.Regex
            .Matches(script, "\"[^\"]+\"")
            .Select(match => match.Value)
            .Distinct()
            .ToList();

        Assert.True(quoted.Count == 0, "Quoted identifiers left in DDL: " + string.Join(", ", quoted));
    }

    // Every hand-written schema file has to be safe to run twice.
    //
    // deploy/apply-schema.sh applies the whole set in repeated passes, tolerating
    // failures, until a pass completes with none — that is how it copes with the files
    // not being in dependency order. The design only works because re-running an
    // already-applied file does nothing. One unguarded CREATE TABLE makes every pass
    // after the first fail on it for ever, and the script reports "real errors, not
    // ordering" about a file that is perfectly fine.
    //
    // Held by hand across all of them until now. This is so it stays held.
    [Fact]
    public void EveryDeployScriptIsSafeToRunTwice()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);

        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "deploy")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);

        string[] files = Directory.GetFiles(
            Path.Combine(directory.FullName, "deploy"), "schema-*.sql");

        // A guard against the check quietly passing because it found nothing — an
        // empty glob would make this test green for the wrong reason.
        Assert.NotEmpty(files);

        List<string> offenders = [];

        foreach (string file in files)
        {
            foreach (Match match in UnguardedCreate().Matches(File.ReadAllText(file)))
            {
                offenders.Add($"{Path.GetFileName(file)}: {match.Value.Trim()}");
            }
        }

        Assert.True(
            offenders.Count == 0,
            "CREATE without IF NOT EXISTS — apply-schema.sh runs every file on every "
            + "pass, so these would fail from the second pass on: "
            + string.Join("; ", offenders));
    }

    // Enum values written by hand have to be spelled the way the application spells them.
    //
    // This is the one value in the system no other test can check. Every enum here is
    // stored with HasConversion<string>(), which writes the member's name, and the
    // integration tests write and read through EF — so both sides agree even when a
    // deploy script disagrees with both. Postgres compares text case-sensitively, so
    // 'active' where the code means 'Active' produces a row that exists, satisfies its
    // constraints, and is invisible to every query. It cost a deployed environment where
    // the password was right and the answer was "your account is not active at any
    // company".
    [Fact]
    public void HandWrittenStatusValuesMatchTheirEnum()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);

        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "deploy")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);

        string[] files = Directory.GetFiles(
            Path.Combine(directory.FullName, "deploy"), "schema-*.sql");

        Assert.NotEmpty(files);

        // The names every enum in the model contributes, so a value is judged against
        // the whole vocabulary rather than one type guessed from the column.
        HashSet<string> known =
        [
            .. typeof(Motee.Domain.Tenants.MembershipStatus).Assembly
                .GetTypes()
                .Where(type => type.IsEnum)
                .SelectMany(Enum.GetNames),
        ];

        List<string> offenders = [];

        foreach (string file in files)
        {
            // Comments stripped first: prose explaining which spelling was wrong has to
            // be able to name it without failing the check that it is wrong.
            string sql = string.Join(
                "\n",
                File.ReadAllLines(file).Select(line =>
                {
                    int comment = line.IndexOf("--", StringComparison.Ordinal);

                    return comment >= 0 ? line[..comment] : line;
                }));

            foreach (Match match in QuotedStatus().Matches(sql))
            {
                string value = match.Groups["value"].Value;

                // Only values that are an enum name but for their casing. Anything else
                // is a free-text status column or a word that is not an enum at all, and
                // guessing about those would make this test noise.
                if (!known.Contains(value)
                    && known.Any(name => name.Equals(value, StringComparison.OrdinalIgnoreCase))
                    && !IsSlug(sql, match.Index))
                {
                    offenders.Add($"{Path.GetFileName(file)}: '{value}'");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "These are enum members with the wrong casing, which no query will match: "
            + string.Join("; ", offenders));
    }

    // Every single-quoted word in the file. Deliberately not tied to a column name:
    // the value that broke this was a bare literal in an INSERT's column list, where
    // nothing nearby says which column it lands in.
    [GeneratedRegex(@"'(?<value>[A-Za-z]{2,40})'")]
    private static partial Regex QuotedStatus();

    // A value compared against a *_slug column, which is the one place a camelCased
    // enum name is correct rather than mis-cased.
    //
    // Role.ToSlug lowercases the first character — Role.HrManager becomes 'hrManager' —
    // so a slug matched against access_levels.template_slug looks to the check above
    // exactly like the mistake it exists to catch. Narrowed to the column rather than
    // to the values, because the check is worth keeping sharp everywhere else: a status
    // written in the wrong case matches no row and fails silently.
    private static bool IsSlug(string sql, int at)
    {
        int lineStart = sql.LastIndexOf('\n', Math.Min(at, sql.Length - 1)) + 1;

        return sql[lineStart..at].Contains("_slug", StringComparison.Ordinal);
    }

    [Fact]
    public void EveryTableAndColumnIsSnakeCase()
    {
        using MoteeDbContext context = BuildContext();

        List<string> offenders = [];

        foreach (Microsoft.EntityFrameworkCore.Metadata.IEntityType entityType in context.Model.GetEntityTypes())
        {
            string? table = entityType.GetTableName();

            if (table is not null && !IsSnakeCase(table))
            {
                offenders.Add($"table {table}");
            }

            foreach (Microsoft.EntityFrameworkCore.Metadata.IProperty property in entityType.GetProperties())
            {
                string column = property.GetColumnName();

                if (!IsSnakeCase(column))
                {
                    offenders.Add($"column {table}.{column}");
                }
            }
        }

        Assert.True(offenders.Count == 0, string.Join(", ", offenders));
    }

    private static bool IsSnakeCase(string value) =>
        value.All(character => char.IsLower(character) || char.IsDigit(character) || character == '_');
}
