using Motee.Domain.Common;

namespace Motee.Domain.Assets;

public enum AssetStatus
{
    // On the books, nobody holding it.
    Available,

    Assigned,

    // Away being repaired or serviced, and nobody is holding it. A status rather than
    // a condition because it answers "where is it" — a Damaged laptop is still on
    // somebody's desk, and this one is on a workshop bench.
    UnderMaintenance,

    // Reported missing. Kept rather than deleted: an audit asks what happened to it,
    // and a laptop that turns up needs somewhere to come back to.
    Lost,

    // End of life — sold, scrapped or written off. Terminal.
    Retired,
}

// The physical state of an asset, as judged by whoever last looked at it. Ordered best
// to worst so a report can sort by it and a chart can colour by severity.
public enum AssetCondition
{
    New,
    Good,
    Fair,

    // Works, but needs repair or replacing. Separate from Lost and Retired, which are
    // statuses rather than conditions: a damaged laptop is still assigned to somebody.
    Damaged,
}

public class Asset : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // The tenant's own label, e.g. "AST-0142". Unique within the tenant, and the
    // thing printed on the sticker someone reads off the underside of a laptop.
    public required string Tag { get; set; }

    public required string Name { get; set; }

    // Free text on purpose. "Laptop" and "Phone" are the obvious ones, but a company
    // vehicle, a uniform and a desk are all assets, and no fixed list survives that.
    public string? Category { get; set; }

    // From the manufacturer, not from us. Distinct from Tag, which is the company's.
    public string? SerialNumber { get; set; }

    public Guid? AssignedToEmployeeId { get; set; }

    public DateOnly? AssignedDate { get; set; }

    public string? Notes { get; set; }

    // What state the thing is in, as somebody looked at it and judged. Distinct from
    // Status, which is where the asset is in its lifecycle: a laptop can be Assigned
    // and Damaged at the same time, and the two answer different questions — one for
    // "who has it", one for "what do we need to replace".
    //
    // A fixed list rather than free text, unlike Category: the point of this field is
    // to be counted, and "Fair" / "fair" / "OK" in one column cannot be.
    public AssetCondition? Condition { get; set; }

    // What it cost, for the replacement budget. Nullable because an asset inherited,
    // donated or simply never priced is a real asset — and a zero would be read as
    // free rather than unknown.
    public decimal? Value { get; set; }

    // A photo of the thing, uploaded first and named here. An id rather than a URL for
    // the same reason an avatar is: the bucket is private, so the only links that work
    // are signed ones and they expire, and the screen was sending the picture inline as
    // a base64 data URL, which the record had nowhere to put and so dropped.
    //
    // What the picture is for is the handover dispute - "this is the state it went out
    // in" - so it is worth keeping beside the condition.
    public Guid? PhotoFileId { get; set; }

    public AssetStatus Status { get; set; } = AssetStatus.Available;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

// Which status changes are legitimate. Without this an asset can be assigned while
// retired, or quietly moved out of Lost with nothing recording that it turned up.
public static class AssetLifecycle
{
    private static readonly Dictionary<AssetStatus, AssetStatus[]> Allowed = new()
    {
        [AssetStatus.Available] =
            [AssetStatus.Assigned, AssetStatus.UnderMaintenance, AssetStatus.Lost, AssetStatus.Retired],

        // Returning goes to Available. Retiring straight from Assigned covers the
        // laptop that dies while someone is holding it.
        [AssetStatus.Assigned] =
            [AssetStatus.Available, AssetStatus.UnderMaintenance, AssetStatus.Lost, AssetStatus.Retired],

        // Fixed, written off, or mislaid by whoever was repairing it. Deliberately not
        // straight to Assigned: coming back through Available is what records that
        // somebody checked it was fit to hand out again.
        [AssetStatus.UnderMaintenance] =
            [AssetStatus.Available, AssetStatus.Lost, AssetStatus.Retired],

        // It turned up, or it is written off. Not to maintenance — something nobody can
        // find cannot be on a bench, so it is found first.
        [AssetStatus.Lost] = [AssetStatus.Available, AssetStatus.Retired],

        // Scrapped is scrapped. Bringing one back is a new record, not a status change.
        [AssetStatus.Retired] = [],
    };

    public static bool CanMove(AssetStatus from, AssetStatus to) =>
        from == to || (Allowed.TryGetValue(from, out AssetStatus[]? allowed) && allowed.Contains(to));
}
