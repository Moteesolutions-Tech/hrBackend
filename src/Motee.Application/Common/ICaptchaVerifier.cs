namespace Motee.Application.Common;

// Whether the caller is a person.
//
// One door needs this and it is the careers link: the only endpoint in the product that
// anybody on the internet may post to. Rate limits bound how fast a single client can
// hammer it; they do nothing about a thousand clients submitting one application each,
// which is what a scripted flood of applicants looks like.
//
// Off is a real implementation rather than a flag every caller remembers to check. A
// caller that has to ask "is the captcha on" is a caller that can forget to, and the
// forgotten one is always the endpoint that needed it.
public interface ICaptchaVerifier
{
    // False when nothing is configured. Worth exposing so the careers page can be told
    // whether to render the widget at all, rather than guessing from a failed submission.
    bool Enabled { get; }

    // True when the challenge passed, or when verification is off. A token that is
    // missing, expired, already spent or minted for another site is false.
    Task<bool> VerifyAsync(
        string? token,
        string? remoteIp,
        CancellationToken cancellationToken = default);
}
