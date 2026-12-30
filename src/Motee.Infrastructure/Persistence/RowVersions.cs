using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Motee.Infrastructure.Persistence;

// The token that says which version of a record somebody was looking at.
//
// Two people with the same form open used to overwrite each other in silence: the
// second save won, the first person's changes were gone, and nothing anywhere said so.
// A record read, edited and saved now carries the version it was read at, and a save
// against a version that has moved on is refused rather than applied.
//
// Postgres's own xmin, not a column of our own. Every row already has one — it is the
// transaction that last wrote the tuple — so this needs no schema change, no migration
// on the six tables it covers, and above all no writer anywhere remembering to
// increment anything. A hand-maintained version column is wrong the first time somebody
// updates a row without touching it, and that is a bug nobody finds until two people
// lose an afternoon's work.
//
// Mapped as a plain read-only shadow property rather than through
// UseXminAsConcurrencyToken. The difference matters: a concurrency token makes *every*
// update to these entities fail if the loaded row has moved, including the many
// internal writes that never came from a form and have no version to check. The whole
// point here is that a save without a token is still accepted — see Stale — so the
// comparison is made where the request is handled and nowhere else.
internal static class RowVersions
{
    private const string Property = "xmin";

    // The guarded form needs a name of its own: see Guard.
    private const string Version = "RowVersion";

    // Called from the entity configuration. The column is a system column, so nothing
    // is created and nothing has to be kept up to date.
    public static void Track<T>(EntityTypeBuilder<T> builder)
        where T : class =>
        Map(builder);

    // The same column, but checked on every write rather than only when a form sends a
    // token — so an update against a row that has moved is refused by the database, and
    // the caller is told rather than quietly winning.
    //
    // The opposite trade-off from Track, and only for records where every writer wants
    // it. Track exists because a concurrency token would fail the many internal writes
    // that never came from a form and have no version to compare; an offer signature has
    // three writers in total — issue, withdraw and sign — and all three are the kind of
    // write that must lose to whoever got there first. A candidate's signature is the
    // one row in the product that exists to be evidence, so "the last write wins" is the
    // wrong rule for it: the first does.
    // Its own property name, mapped to the same system column, rather than reusing
    // Map's. A shadow property called "xmin" that is also marked a concurrency token is
    // dropped from the model without a word — the configuration reads as though the
    // guard is there and at runtime it is not — and UseXminAsConcurrencyToken, which
    // used to do this, was removed in Npgsql 7. This is the shape its release notes
    // replaced it with.
    public static void Guard<T>(EntityTypeBuilder<T> builder)
        where T : class =>
        builder.Property<uint>(Version)
            .HasColumnName(Property)
            .HasColumnType("xid")
            .ValueGeneratedOnAddOrUpdate()
            .IsConcurrencyToken();

    private static PropertyBuilder<uint> Map<T>(EntityTypeBuilder<T> builder)
        where T : class =>
        builder.Property<uint>(Property)
            .HasColumnName(Property)

            // Stated, because without it EF reads the column back as a bigint and
            // Npgsql refuses: xid is its own type and has its own reader.
            .HasColumnType("xid")
            .ValueGeneratedOnAddOrUpdate();

    // What to hand the client. A string because it is an opaque token: a number invites
    // somebody to compare, increment or round it, and none of those mean anything.
    public static string Of<T>(DbContext dbContext, T entity)
        where T : class =>
        Format(dbContext.Entry(entity).Property<uint>(Property).CurrentValue);

    public static string Format(uint version) =>
        version.ToString(CultureInfo.InvariantCulture);

    // Reads it straight from a query, for a list that projects rather than materialising
    // entities.
    public static uint In<T>(T row)
        where T : class =>
        EF.Property<uint>(row, Property);

    // Whether a save should be refused.
    //
    // Nothing supplied is accepted, deliberately and for now: the forms are being
    // changed to send it, and a backend that insisted from the first deployment would
    // break every screen that had not caught up yet. The check is real the moment a
    // form sends a token, which is what makes rolling it out screen by screen possible.
    //
    // A token that is not one of ours — truncated, invented, from another record —
    // counts as stale. It is not a version this row was ever read at, so "reload and try
    // again" is the honest answer, and a 400 here would send a client looking for a
    // malformed field it does not have.
    public static bool Stale(string? supplied, string current) =>
        !string.IsNullOrWhiteSpace(supplied)
        && !string.Equals(supplied.Trim(), current, StringComparison.Ordinal);
}
