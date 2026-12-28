using Motee.Application.Common;

namespace Motee.Infrastructure.Common;

// What the careers link gets until a Turnstile secret is configured.
//
// A real registration rather than a null check at the call site: the endpoint asks the
// same question whether or not anybody has keys yet, and the answer is decided once, in
// one place, at startup.
internal sealed class NoCaptcha : ICaptchaVerifier
{
    public bool Enabled => false;

    public Task<bool> VerifyAsync(
        string? token,
        string? remoteIp,
        CancellationToken cancellationToken = default) => Task.FromResult(true);
}
