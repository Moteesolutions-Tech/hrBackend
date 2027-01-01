namespace Motee.Domain.Auth;

public class RefreshToken
{
    public Guid Id { get; set; }

    public required Guid UserId { get; set; }

    // Which company this session is for.
    //
    // On the token rather than derived from the account, because an account can belong to
    // several and only the session knows which one was chosen. Re-issuing used to read
    // the account's own column, which moved a session to a different company at the next
    // automatic refresh — and granted the owner bypass if that company was one they own.
    //
    // Nullable only for rows issued before the column existed. The service treats null as
    // "work it out, and refuse if it is ambiguous" rather than picking.
    public Guid? TenantId { get; set; }

    // SHA-256 of the value handed to the client. The raw token is never stored, so a
    // database leak does not hand over live sessions.
    public required string TokenHash { get; set; }

    public required DateTimeOffset CreatedAt { get; set; }

    public required DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    // Set when this token is rotated. Presenting a token that already has a
    // successor means the value leaked, and the whole chain is revoked.
    public Guid? ReplacedByTokenId { get; set; }

    // Which sign-in this token belongs to, the same value for every token in a
    // rotation chain.
    //
    // The row's own id cannot answer that: refreshing replaces the row, so an access
    // token naming one would stop naming anything fifteen minutes later. This is what
    // the access token's sid claim carries, and what lets the device list say which
    // row is the device reading it - which it used to guess from the browser string
    // and the address, marking the wrong row when somebody signed in twice from one
    // browser, so revoking "the other session" signed out the one they were using.
    //
    // Nullable only for rows written before the column existed.
    public Guid? SessionId { get; set; }

    public string? CreatedByIp { get; set; }

    // What the security screen names the device with. Without it every row in
    // the trusted-devices list reads as the same unnamed device, which is no
    // help to somebody trying to spot the one that is not theirs.
    public string? CreatedByUserAgent { get; set; }
}
