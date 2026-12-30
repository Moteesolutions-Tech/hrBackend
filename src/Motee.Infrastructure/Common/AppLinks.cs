using Microsoft.Extensions.Configuration;

namespace Motee.Infrastructure.Common;

// Links that go into emails point at the web app, not the API. A relative path is
// not clickable in a mail client, so the base has to come from configuration —
// deriving it from the request would let a forged Host header rewrite where an
// invitation sends people.
internal sealed class AppLinks(IConfiguration configuration)
{
    private string BaseUrl =>
        configuration["App:BaseUrl"]?.TrimEnd('/')
        ?? throw new InvalidOperationException(
            "App:BaseUrl is not configured. Emailed links need the address of the web "
            + "app, for example https://app.motee.com.");

    public string Join(string token) => $"{BaseUrl}/join/{token}";

    public string SignIn => $"{BaseUrl}/login";

    // Where a scheduled report lands. Into the app rather than at the file, because a
    // report that arrives unasked must not be forwardable out of the company — the
    // recipient signs in and mints their own download. The export id is carried so the
    // screen can open straight at the right one instead of showing a list.
    public string ScheduledReport(Guid exportId) =>
        $"{BaseUrl}/operations/reports?export={exportId}";

    public string ForgotPassword => $"{BaseUrl}/forgot-password";
}
