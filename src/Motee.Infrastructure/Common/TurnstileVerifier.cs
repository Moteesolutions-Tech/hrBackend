using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Motee.Application.Common;

namespace Motee.Infrastructure.Common;

// Cloudflare Turnstile, for the careers link.
//
// Chosen over reCAPTCHA because the careers page is the one screen a candidate meets
// before they have any relationship with the company, and Turnstile is the one that does
// not send their browsing to an advertising network to get there.
internal sealed class TurnstileVerifier(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    ILogger<TurnstileVerifier> logger) : ICaptchaVerifier
{
    public const string HttpClientName = "turnstile";

    private const string VerifyUrl =
        "https://challenges.cloudflare.com/turnstile/v0/siteverify";

    private readonly string? _secret = Trimmed(configuration["Captcha:Turnstile:SecretKey"]);

    public bool Enabled => _secret is not null;

    public async Task<bool> VerifyAsync(
        string? token,
        string? remoteIp,
        CancellationToken cancellationToken = default)
    {
        if (_secret is not string secret)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        try
        {
            HttpClient client = httpClientFactory.CreateClient(HttpClientName);

            // Form-encoded, which is what the endpoint takes. The applicant's address is
            // sent because Cloudflare scores the challenge against it; it is the address
            // of whoever is applying and goes nowhere else.
            Dictionary<string, string> fields = new(StringComparer.Ordinal)
            {
                ["secret"] = secret,
                ["response"] = token,
            };

            if (!string.IsNullOrWhiteSpace(remoteIp))
            {
                fields["remoteip"] = remoteIp;
            }

            using FormUrlEncodedContent body = new(fields);

            HttpResponseMessage response = await client.PostAsync(
                VerifyUrl, body, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                // Cloudflare being unreachable is not evidence the caller is a robot.
                // Refusing here would take the careers page down with them, and the rate
                // limits still stand, so an outage degrades to "no captcha" rather than
                // "no applications".
                logger.LogWarning(
                    "Turnstile returned {Status}; letting the application through.",
                    (int)response.StatusCode);

                return true;
            }

            TurnstileResponse? verdict = await response.Content
                .ReadFromJsonAsync<TurnstileResponse>(cancellationToken);

            if (verdict is { Success: false, ErrorCodes.Length: > 0 })
            {
                // The codes say which of "expired", "already used" and "wrong site key"
                // it was, and none of them identify the applicant.
                logger.LogInformation(
                    "Turnstile refused a challenge: {Errors}.",
                    string.Join(", ", verdict.ErrorCodes));
            }

            return verdict?.Success ?? true;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(
                exception, "Could not reach Turnstile; letting the application through.");

            return true;
        }
    }

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed record TurnstileResponse
    {
        [JsonPropertyName("success")]
        public bool Success { get; init; }

        [JsonPropertyName("error-codes")]
        public string[] ErrorCodes { get; init; } = [];
    }
}
