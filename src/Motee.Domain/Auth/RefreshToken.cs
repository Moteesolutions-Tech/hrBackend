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

    public string? CreatedByIp { get; set; }

    // What the security screen names the device with. Without it every row in
    // the trusted-devices list reads as the same unnamed device, which is no
    // help to somebody trying to spot the one that is not theirs.
    public string? CreatedByUserAgent { get; set; }
}
