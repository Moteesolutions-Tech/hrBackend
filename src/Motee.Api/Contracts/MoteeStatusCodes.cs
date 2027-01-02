namespace Motee.Api.Contracts;

// Stable business codes the frontend can branch on, decoupled from HTTP. Generic
// ones mirror their HTTP status; domain-specific ones use the 1000 range so a new
// business outcome never collides with a status code.
public static class MoteeStatusCodes
{
    public const string Success = "00";
    public const string Created = "01";

    public const string InvalidRequest = "400";
    public const string Unauthorized = "401";
    public const string Forbidden = "403";
    public const string NotFound = "404";
    public const string Conflict = "409";

    // The thing existed and no longer does — an expired invitation, not a wrong one.
    public const string Gone = "410";

    // The request body is bigger than the endpoint accepts.
    public const string PayloadTooLarge = "413";
    public const string TooManyRequests = "429";
    public const string InternalServerError = "500";

    public const string OtpIncorrect = "1001";
    public const string OtpExpired = "1002";
    public const string OtpLockedOut = "1003";
    public const string OtpAlreadyUsed = "1004";
    public const string EmailNotConfirmed = "1005";

    // Self-service was asked of an account that is not an employee — in practice the
    // company's owner, who runs the account rather than working there.
    //
    // Its own code rather than a bare 403 because the client's correct response is not
    // to show an error: it is to not offer the screen. A 403 says "you may not", which
    // invites a retry or a permission hunt; this says "there is nothing of yours here",
    // which is a different thing and permanent for the account.
    public const string NotAnEmployee = "1006";

    // The approval chain this request would start asks the person submitting it to sign a
    // declaration, and none was sent. Nothing was saved.
    //
    // Its own code, and the same one from every module that starts a chain, because the
    // client's correct response is neither an error banner nor a retry: it is to collect
    // the signature and submit the same request again. A bare 409 cannot say that, and
    // the alternative clients were left with was matching the words of the message.
    public const string SignatureRequired = "1007";

    public static IReadOnlyList<string> All =>
    [
        Success, Created,
        InvalidRequest, Unauthorized, Forbidden, NotFound, Conflict, Gone, PayloadTooLarge,
        TooManyRequests, InternalServerError,
        OtpIncorrect, OtpExpired, OtpLockedOut, OtpAlreadyUsed,
        EmailNotConfirmed, NotAnEmployee, SignatureRequired,
    ];

    public static int ToHttpStatus(string responseCode) => responseCode switch
    {
        Success => 200,
        Created => 201,
        InvalidRequest => 400,
        Unauthorized => 401,
        Forbidden => 403,
        NotFound => 404,
        Conflict => 409,
        Gone => 410,
        PayloadTooLarge => 413,
        TooManyRequests => 429,

        // An expired code is gone rather than merely wrong.
        OtpExpired => 410,
        OtpIncorrect => 400,
        OtpAlreadyUsed => 409,
        OtpLockedOut => 429,
        EmailNotConfirmed => 403,

        // Forbidden rather than 404: the endpoint is real and the request well formed.
        // What is absent is the caller's standing to have anything there.
        NotAnEmployee => 403,

        // 409 rather than 400: the request itself is well formed and the fields are all
        // valid. What it conflicts with is a rule the company configured after the form
        // was written, which is the distinction a validation error would lose.
        SignatureRequired => 409,

        // Never fall through to 200 — an unmapped code is a bug, not a success.
        _ => 500,
    };
}
