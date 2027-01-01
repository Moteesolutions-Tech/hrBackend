using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Motee.Api.Contracts;
using Motee.Application.Auth;

namespace Motee.Api.Http;

internal static class RateLimitSetup
{
    // Applied to the anonymous auth endpoints. Everything behind a token is already
    // bounded by having to hold one, and by the permission checks after it.
    public const string AuthPolicy = "auth";

    // The two anonymous endpoints that cost something real. Registering creates a
    // tenant, eight access levels and a password hash before sending mail; forgotten
    // password sends mail to an address the caller names. One limit covering both those
    // and a lookup like verify-otp is wrong at one end or the other.
    public const string ExpensiveAuthPolicy = "auth-expensive";

    // Reading a job from the careers link. Anonymous, and meant to be shared widely — a
    // post that reaches a few thousand people is the point of the link existing, so this
    // is the most generous limit here.
    public const string CareersPolicy = "careers";

    // Storing a file and writing an applicant. Both cost something real and neither is
    // something a candidate does repeatedly, so this is tight.
    public const string CareersWritePolicy = "careers-write";

    public static IServiceCollection AddMoteeRateLimiting(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // Deliberately generous. Partitioning by IP is the only option before model
        // binding, and mobile networks in the countries this serves put whole regions
        // behind a handful of carrier-grade NAT addresses — so a tight per-IP limit
        // locks out an office or a city rather than an attacker. This exists to stop
        // volume, not to be the only control: the OTP resend cooldown and Identity's
        // account lockout are what bound per-account abuse.
        int permitPerMinute = configuration.GetValue<int?>("RateLimit:AuthPerMinute") ?? 20;

        // A company registers once, and a person forgets their password rarely, so this
        // can be far tighter than the general limit without touching normal use — while
        // still stopping someone creating tenants or sending mail in bulk.
        int expensivePerWindow = configuration.GetValue<int?>("RateLimit:ExpensiveAuthPer5Min") ?? 10;

        // Reading a careers page. Higher than the auth limit because a shared link is read
        // by many people from one carrier address at once, which is the normal case rather
        // than the attack.
        int careersPerMinute = configuration.GetValue<int?>("RateLimit:CareersPerMinute") ?? 60;

        // Applying and attaching. A candidate uploads a CV and a cover letter and sends one
        // application, so five minutes of this is several times what anybody needs.
        int careersWritePerWindow =
            configuration.GetValue<int?>("RateLimit:CareersWritePer5Min") ?? 15;

        services.AddRateLimiter(options =>
        {
            options.AddPolicy(CareersPolicy, context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ClientKey(context),
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = careersPerMinute,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                    }));

            options.AddPolicy(CareersWritePolicy, context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ClientKey(context),
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = careersWritePerWindow,
                        Window = TimeSpan.FromMinutes(5),
                        QueueLimit = 0,
                    }));

            options.AddPolicy(AuthPolicy, context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ClientKey(context),
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = permitPerMinute,
                        Window = TimeSpan.FromMinutes(1),

                        // No queue. Holding a request to admit it later means a caller
                        // being throttled still occupies a connection, which is the
                        // resource the limit is protecting.
                        QueueLimit = 0,
                    }));

            options.AddPolicy(ExpensiveAuthPolicy, context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ClientKey(context),
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = expensivePerWindow,
                        Window = TimeSpan.FromMinutes(5),
                        QueueLimit = 0,
                    }));

            options.OnRejected = async (context, cancellationToken) =>
            {
                context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.HttpContext.Response.ContentType = "application/json";

                // Clients already read Retry-After from the OTP resend path, so the
                // header means the same thing everywhere it appears.
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out TimeSpan retryAfter))
                {
                    context.HttpContext.Response.Headers.RetryAfter =
                        ((int)Math.Ceiling(retryAfter.TotalSeconds))
                        .ToString(System.Globalization.CultureInfo.InvariantCulture);
                }

                // The envelope every other response uses. A bare 429 from the
                // middleware would be the one reply the frontend cannot parse.
                await context.HttpContext.Response.WriteAsync(
                    JsonSerializer.Serialize(
                        ServiceResponse<object?>.Failure(
                            MoteeStatusCodes.TooManyRequests,
                            "Too many requests. Wait a moment and try again."),
                        JsonOptions),
                    cancellationToken);
            };
        });

        return services;
    }

    // Who to count against. The signed-in account where there is one, and the address
    // otherwise.
    //
    // Partitioning by address is the only option for an anonymous caller, and it is the
    // blunt part: a whole office, or a whole city on a mobile network, arrives from one
    // carrier-grade NAT address, so a per-address limit throttles the office. Once a
    // request carries a token there is a better answer, and counting an authenticated
    // caller against their own account means one busy person cannot spend everybody
    // else's budget.
    //
    // The resolved client address, not the socket's — ForwardedHeaders has already run,
    // so behind nginx this is the visitor rather than the proxy. Reading the connection
    // directly is the mistake that makes every caller share one partition, turning a
    // per-client limit into a global one that the first burst exhausts for everybody.
    private static string ClientKey(HttpContext context) =>
        context.User.FindFirst(MoteeClaimTypes.Subject)?.Value is string subject
            ? "user:" + subject
            : context.Items[RequestContextKeys.IpAddress] as string
                ?? context.Connection.RemoteIpAddress?.ToString()
                ?? "unknown";

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);
}
