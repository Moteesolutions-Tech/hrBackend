namespace Motee.Application.Common;

// Observed transport facts only. Jurisdiction lives in ICurrentTenant — an IP
// tells you where a request came from, never which rules apply to the employee.
public interface IRequestContext
{
    string? RequestId { get; }

    string? CorrelationId { get; }

    string? UserId { get; }

    // Which sign-in this request belongs to, from the token's own sid claim.
    //
    // Not the same as the user: one person signs in on a laptop and a phone and holds
    // two. Needed because "this device" has to be identifiable to the device list -
    // guessing it from the browser string and the address marked the wrong row, and
    // revoking signed the other one out.
    //
    // Null for a token minted before the claim existed, and for anything running
    // outside a request.
    string? SessionId { get; }

    // Where a finished background job sends its result — the person who asked for it,
    // not whoever the worker happens to be running as.
    string? UserEmail { get; }

    // Real caller only when the reverse proxy is trusted — see ForwardedHeaders setup.
    string? IpAddress { get; }

    string? UserAgent { get; }

    // Where the request was aimed, as the route template rather than the resolved path:
    // "employees/{id}" groups, "employees/9f3c…" produces a distinct value per record
    // and makes the audit screen's filter useless.
    //
    // Both are known when the request arrives, so the audit trail can carry them
    // without waiting for a response — which is what keeps an entry and the change it
    // describes in the same transaction.
    string? Endpoint { get; }

    string? HttpMethod { get; }

    // How long this request has been running, or null outside a request.
    //
    // Read rather than stored, so a caller asking twice gets two answers — the second
    // larger. An audit entry is written inside the change's own transaction, so the only
    // duration it can honestly carry is the time up to that commit; the response has not
    // been written yet and a second write afterwards would be a row that exists before
    // it is true.
    TimeSpan? Elapsed { get; }
}
