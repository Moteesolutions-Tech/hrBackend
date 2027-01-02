using Asp.Versioning;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Motee.Api.Http;
using Motee.Api.Contracts;
using Motee.Api.Contracts.Auth;
using Motee.Application.Auth;
using Motee.Application.Common;
using Motee.Application.Settings;
using Motee.Domain.Auth;
using Motee.Application.Tenancy;
using Motee.Domain.Authorization;
using Motee.Domain.Settings;
using Motee.Domain.Tenants;

namespace Motee.Api.Controllers;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/auth")]
// Most endpoints here are reachable without a token, so nothing but this bounds how
// often one caller can reach them. The authenticated parts of the API are bounded by
// having to hold a token at all.
//
// The exceptions carry [Authorize] themselves: /me, /companies and /switch-company all
// answer questions about the caller, so there is no caller to answer about without one.
// EndpointAuthenticationTests is what catches a new route that forgot — it caught these
// two.
//
// It is a volume limit, not the per-account control: the OTP resend cooldown and
// Identity's lockout after five failed passwords are what stop one person being
// targeted, and they keep working when an attacker changes address.
[EnableRateLimiting(RateLimitSetup.AuthPolicy)]
public class AuthController(
    ITenantRegistrationService registration,
    IOtpService otp,
    ILoginService login,
    IRefreshTokenService refreshTokens,
    IPasswordResetService passwordReset,
    IPasswordChangeService passwordChange,
    ISessionIssuer sessionIssuer,
    IUserPermissions userPermissions,
    IEnabledFeatures enabledFeatures,
    ICurrentTenant currentTenant,
    ITenantRepository tenants,
    ITenantLogoLinker logos,
    IRequestContext requestContext,
    IUserLookup users,
    IValidator<RegisterTenantRequest> registerValidator) : ApiControllerBase
{
    [HttpPost("register")]
    [ProducesResponseType<RegisterResponse>(StatusCodes.Status201Created)]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitSetup.ExpensiveAuthPolicy)]
    public async Task<IActionResult> Register(
        RegisterTenantRequest request,
        CancellationToken cancellationToken)
    {
        ValidationResult validation = await registerValidator.ValidateAsync(request, cancellationToken);

        if (!validation.IsValid)
        {
            return Failure<RegisterResponse>(
                MoteeStatusCodes.InvalidRequest,
                string.Join(" ", validation.Errors.Select(error => error.ErrorMessage)));
        }

        RegisterTenantResult result = await registration.RegisterAsync(request, cancellationToken);

        if (!result.Succeeded)
        {
            return Failure<RegisterResponse>(
                result.IsConflict ? MoteeStatusCodes.Conflict : MoteeStatusCodes.InvalidRequest,
                string.Join(" ", result.Errors));
        }

        // Nothing was created, so there is no account to send a code for. The owner has
        // already been emailed to say the address is in use; from here the two paths
        // must be indistinguishable to the caller.
        if (!result.AlreadyRegistered)
        {
            // Issued after the transaction commits — sending mail inside it would hold
            // the transaction open across a network call.
            await otp.IssueAsync(result.UserId, OtpPurpose.EmailVerification, cancellationToken);
        }

        // One response, one message, both cases. "Account created" would have given the
        // answer away in the wording even with an identical body.
        return CreatedEnvelope(
            new RegisterResponse
            {
                Email = request.Email.Trim(),
                VerificationRequired = true,
            },
            "Check your email for a 6-digit code.");
    }

    [HttpPost("verify-otp")]
    [ProducesResponseType<LoginResponse>(StatusCodes.Status200OK)]
    [AllowAnonymous]
    public async Task<IActionResult> VerifyOtp(
        VerifyOtpApiRequest request,
        CancellationToken cancellationToken)
    {
        Guid? userId = await users.FindIdByEmailAsync(request.Email, cancellationToken);

        // An unknown address answers exactly as a known one with a wrong code does.
        // Anything else would turn this endpoint into the enumeration oracle that
        // register no longer is.
        if (userId is null)
        {
            return Failure<LoginResponse>(
                MoteeStatusCodes.OtpIncorrect, "That code is not correct.");
        }

        OtpAttemptOutcome outcome = await otp.VerifyAsync(
            userId.Value, OtpPurpose.EmailVerification, request.Code, cancellationToken);

        if (outcome == OtpAttemptOutcome.Verified)
        {
            // Signed in on the spot. Verifying the code proves control of the mailbox,
            // and the password was set moments earlier during sign-up, so sending the
            // user back to a login screen asks them to re-prove what is already known.
            // One company by definition: the code being verified is the one sent at
            // sign-up, so the only membership that can exist is the company just
            // created. An account with a choice to make goes through login to make it.
            IssuedSession? session = await sessionIssuer.IssueForOnlyCompanyAsync(
                userId.Value, requestContext.IpAddress, cancellationToken);

            if (session is null)
            {
                return Failure<LoginResponse>(
                    MoteeStatusCodes.InternalServerError, "Verification failed.");
            }

            return Ok(
                new LoginResponse
                {
                    AccessToken = session.AccessToken.Value,
                    ExpiresAt = session.AccessToken.ExpiresAt,
                    RefreshToken = session.RefreshToken.Value,
                    RefreshTokenExpiresAt = session.RefreshToken.ExpiresAt,
                    UserId = session.UserId,
                    TenantId = session.TenantId,
                    OnboardingCompleted = session.OnboardingCompleted,
                },
                "Email verified.");
        }

        return outcome switch
        {
            OtpAttemptOutcome.IncorrectCode =>
                Failure<LoginResponse>(MoteeStatusCodes.OtpIncorrect, "That code is not correct."),
            OtpAttemptOutcome.Expired =>
                Failure<LoginResponse>(MoteeStatusCodes.OtpExpired, "That code has expired. Request a new one."),
            OtpAttemptOutcome.LockedOut =>
                Failure<LoginResponse>(MoteeStatusCodes.OtpLockedOut, "Too many attempts. Request a new code."),
            OtpAttemptOutcome.AlreadyUsed =>
                Failure<LoginResponse>(MoteeStatusCodes.OtpAlreadyUsed, "That code has already been used."),
            _ => Failure<LoginResponse>(MoteeStatusCodes.InternalServerError, "Verification failed."),
        };
    }

    [HttpPost("resend-otp")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [AllowAnonymous]
    public async Task<IActionResult> ResendOtp(
        ResendOtpApiRequest request,
        CancellationToken cancellationToken)
    {
        Guid? userId = await users.FindIdByEmailAsync(request.Email, cancellationToken);

        // An unknown address gets the same answer as a known one. Saying "no such
        // account" here would hand back exactly what register refuses to disclose.
        if (userId is null)
        {
            return Ok<object?>(null, "A new code is on its way.");
        }

        OtpIssueResult result = await otp.IssueAsync(
            userId.Value, OtpPurpose.EmailVerification, cancellationToken);

        if (!result.Sent)
        {
            Response.Headers.RetryAfter = ((int)Math.Ceiling(result.RetryAfter.TotalSeconds))
                .ToString(System.Globalization.CultureInfo.InvariantCulture);

            return Failure<object?>(
                MoteeStatusCodes.TooManyRequests,
                $"A code was sent recently. Try again in {result.RetryAfter.TotalSeconds:0} seconds.");
        }

        return Ok<object?>(null, "A new code is on its way.");
    }

    [HttpPost("login")]
    [ProducesResponseType<LoginResponse>(StatusCodes.Status200OK)]
    [AllowAnonymous]
    public async Task<IActionResult> Login(
        LoginApiRequest request,
        CancellationToken cancellationToken)
    {
        LoginResult result = await login.LoginAsync(
            new LoginRequest
            {
                Email = request.Email,
                Password = request.Password,
                TenantId = request.TenantId,
                IpAddress = requestContext.IpAddress,
            },
            cancellationToken);

        switch (result.Outcome)
        {
            case LoginOutcome.Succeeded:
                return Ok(new LoginResponse
                {
                    AccessToken = result.AccessToken!.Value,
                    ExpiresAt = result.AccessToken.ExpiresAt,
                    RefreshToken = result.RefreshToken?.Value,
                    RefreshTokenExpiresAt = result.RefreshToken?.ExpiresAt,
                    UserId = result.UserId,
                    TenantId = result.TenantId,
                    OnboardingCompleted = result.OnboardingCompleted,
                });

            // Right credentials, several companies. Answered 200 with the list rather
            // than as a failure: nothing went wrong, the flow simply has one more step,
            // and a client that treats it as an error would show a red banner to
            // somebody who typed everything correctly.
            case LoginOutcome.TenantSelectionRequired:
                return Ok(
                    new ChooseCompanyResponse
                    {
                        Companies =
                        [
                            .. result.Companies.Select(company => new SignInCompanyResponse
                            {
                                TenantId = company.TenantId,
                                Name = company.Name,
                                Slug = company.Slug,
                                LogoUrl = company.LogoUrl,
                                LastSelectedAt = company.LastSelectedAt,
                            }),
                        ],
                    },
                    "Choose a company to sign in to.");

            // The password was right and there is nowhere to go: every membership
            // suspended, or none created. Said distinctly because the answer is "ask
            // your administrator", which "incorrect email or password" would send
            // somebody round the wrong loop forever.
            case LoginOutcome.NoCompany:
                return Failure<LoginResponse>(
                    MoteeStatusCodes.Forbidden,
                    "Your account is not active at any company. Ask your administrator.");

            case LoginOutcome.EmailNotConfirmed:
                return Failure<LoginResponse>(
                    MoteeStatusCodes.EmailNotConfirmed, "Verify your email before signing in.");

            case LoginOutcome.LockedOut:
                return Failure<LoginResponse>(
                    MoteeStatusCodes.TooManyRequests, "Too many failed attempts. Try again later.");

            // Said plainly, and with the way out. Reporting it as bad
            // credentials would send somebody who typed their password
            // correctly round the same loop typing it again.
            case LoginOutcome.PasswordExpired:
                return Failure<LoginResponse>(
                    MoteeStatusCodes.Unauthorized,
                    "Your password has expired under your company's policy. "
                    + "Use \"Forgot password\" to set a new one.");

            default:
                return Failure<LoginResponse>(
                    MoteeStatusCodes.Unauthorized, "Incorrect email or password.");
        }
    }

    // The companies this session could move to, for the switcher in the shell.
    //
    // Separate from /auth/me so a client can render the switcher without re-reading
    // permissions, and because this is the one list that is deliberately *not* about the
    // company currently in the token.
    [HttpGet("companies")]
    [Authorize]
    [DisableRateLimiting]
    [ProducesResponseType<IReadOnlyList<SignInCompanyResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Companies(CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirst(MoteeClaimTypes.Subject)?.Value, out Guid userId))
        {
            return Failure<IReadOnlyList<SignInCompanyResponse>>(
                MoteeStatusCodes.Unauthorized, "Sign in first.");
        }

        IReadOnlyList<SignInCompany> companies =
            await login.CompaniesAsync(userId, cancellationToken);

        return Ok<IReadOnlyList<SignInCompanyResponse>>(
        [
            .. companies.Select(company => new SignInCompanyResponse
            {
                TenantId = company.TenantId,
                Name = company.Name,
                Slug = company.Slug,
                LogoUrl = company.LogoUrl,
                LastSelectedAt = company.LastSelectedAt,
            }),
        ]);
    }

    // Moving to another of the caller's companies without signing in again.
    //
    // Returns a whole new session rather than mutating the current one, because the
    // company is inside the signed token: there is no way to change it in place, and
    // pretending otherwise would leave a client holding a token for the company it
    // thinks it has left.
    //
    // The old refresh token is left alone deliberately — somebody switching company has
    // not ended their other session, and on a second tab it may still be in use.
    [HttpPost("switch-company")]
    [Authorize]
    [ProducesResponseType<LoginResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> SwitchCompany(
        SwitchCompanyApiRequest request,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirst(MoteeClaimTypes.Subject)?.Value, out Guid userId))
        {
            return Failure<LoginResponse>(MoteeStatusCodes.Unauthorized, "Sign in first.");
        }

        LoginResult result = await login.SwitchCompanyAsync(
            userId, request.TenantId, requestContext.IpAddress, cancellationToken);

        return result.Outcome == LoginOutcome.Succeeded
            ? Ok(new LoginResponse
            {
                AccessToken = result.AccessToken!.Value,
                ExpiresAt = result.AccessToken.ExpiresAt,
                RefreshToken = result.RefreshToken?.Value,
                RefreshTokenExpiresAt = result.RefreshToken?.ExpiresAt,
                UserId = result.UserId,
                TenantId = result.TenantId,
                OnboardingCompleted = result.OnboardingCompleted,
            })
            : Failure<LoginResponse>(
                MoteeStatusCodes.Forbidden, "You do not have access to that company.");
    }

    [HttpPost("forgot-password")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitSetup.ExpensiveAuthPolicy)]
    public async Task<IActionResult> ForgotPassword(
        ForgotPasswordApiRequest request,
        CancellationToken cancellationToken)
    {
        await passwordReset.RequestAsync(request.Email, cancellationToken);

        // The same answer whether or not the address exists.
        return Ok<object?>(null, "If that address has an account, a 6-digit code is on its way.");
    }

    [HttpPost("reset-password")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [AllowAnonymous]
    public async Task<IActionResult> ResetPassword(
        ResetPasswordApiRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.NewPassword)
            || request.NewPassword.Length < RegisterTenantValidator.MinimumPasswordLength)
        {
            return Failure<object?>(
                MoteeStatusCodes.InvalidRequest,
                $"Password must be at least {RegisterTenantValidator.MinimumPasswordLength} characters.");
        }

        PasswordResetOutcome outcome = await passwordReset.ResetAsync(
            request.Email, request.Code, request.NewPassword, cancellationToken);

        return outcome switch
        {
            PasswordResetOutcome.Succeeded =>
                Ok<object?>(null, "Password updated. Sign in with your new password."),
            PasswordResetOutcome.Expired =>
                Failure<object?>(MoteeStatusCodes.OtpExpired, "That code has expired. Request a new one."),
            PasswordResetOutcome.LockedOut =>
                Failure<object?>(MoteeStatusCodes.OtpLockedOut, "Too many attempts. Request a new code."),
            PasswordResetOutcome.AlreadyUsed =>
                Failure<object?>(MoteeStatusCodes.OtpAlreadyUsed, "That code has already been used."),
            PasswordResetOutcome.WeakPassword =>
                Failure<object?>(MoteeStatusCodes.InvalidRequest, "That password is not acceptable."),
            PasswordResetOutcome.PreviouslyUsed =>
                Failure<object?>(
                    MoteeStatusCodes.InvalidRequest,
                    "You have used that password before. Choose one you have not used."),
            _ => Failure<object?>(MoteeStatusCodes.OtpIncorrect, "That code is not correct."),
        };
    }

    // Changing a password from inside the product, which had no route at all: the
    // Security section on My Profile had to send somebody round the forgotten-password
    // email to change a password they already knew.
    //
    // Authorize rather than a permission. Everybody has a password and everybody may
    // change their own; there is nothing here an access level could sensibly gate, and
    // the current password is what authorises it.
    //
    // Returns a session, because the change signs every device out including this one.
    // The caller swaps its tokens for these and stays where it was.
    [HttpPost("change-password")]
    [Authorize]
    [ProducesResponseType<LoginResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> ChangePassword(
        ChangePasswordApiRequest request,
        CancellationToken cancellationToken)
    {
        PasswordChangeResult result = await passwordChange.ChangeAsync(
            request.CurrentPassword, request.NewPassword, cancellationToken);

        if (!result.Succeeded)
        {
            return Failure<LoginResponse>(
                result.Outcome switch
                {
                    PasswordChangeOutcome.NotSignedIn => MoteeStatusCodes.Unauthorized,
                    _ => MoteeStatusCodes.InvalidRequest,
                },

                // The validator's own sentence where there is one, because it names what
                // this company requires — a Security section that says "not acceptable"
                // gives somebody nothing to act on.
                result.Refusal ?? result.Outcome switch
                {
                    PasswordChangeOutcome.NotSignedIn => "Sign in first.",
                    PasswordChangeOutcome.WrongPassword =>
                        "That is not your current password.",
                    PasswordChangeOutcome.SameAsCurrent =>
                        "That is the password you already have. Choose a different one.",
                    PasswordChangeOutcome.PreviouslyUsed =>
                        "You have used that password before. Choose one you have not used.",
                    _ => "That password does not meet your company's requirements.",
                });
        }

        // No session only where the account has no usable membership at this company,
        // which an authenticated caller should never hit. The password did change, so
        // this is a success that asks them to sign in again rather than a failure.
        if (result.Session is not IssuedSession session)
        {
            return Ok<LoginResponse?>(null, "Password updated. Sign in with your new password.");
        }

        return Ok(
            new LoginResponse
            {
                AccessToken = session.AccessToken.Value,
                ExpiresAt = session.AccessToken.ExpiresAt,
                RefreshToken = session.RefreshToken.Value,
                RefreshTokenExpiresAt = session.RefreshToken.ExpiresAt,
                UserId = session.UserId,
                TenantId = session.TenantId,
                OnboardingCompleted = session.OnboardingCompleted,
            },
            "Password updated. Your other devices have been signed out.");
    }

    [HttpPost("refresh")]
    [ProducesResponseType<LoginResponse>(StatusCodes.Status200OK)]
    [AllowAnonymous]
    public async Task<IActionResult> Refresh(
        RefreshApiRequest request,
        CancellationToken cancellationToken)
    {
        RefreshResult result = await refreshTokens.RotateAsync(
            request.RefreshToken, requestContext.IpAddress, cancellationToken);

        if (result.Succeeded)
        {
            return Ok(new LoginResponse
            {
                AccessToken = result.AccessToken!.Value,
                ExpiresAt = result.AccessToken.ExpiresAt,
                RefreshToken = result.RefreshToken!.Value,
                RefreshTokenExpiresAt = result.RefreshToken.ExpiresAt,
                UserId = result.UserId,
                TenantId = result.TenantId,
                OnboardingCompleted = result.OnboardingCompleted,
            });
        }

        // Reuse is reported as a plain refusal. Telling the caller their stolen token
        // tripped a leak detector only helps them.
        return Failure<LoginResponse>(
            MoteeStatusCodes.Unauthorized, "Your session has ended. Sign in again.");
    }

    [HttpPost("logout")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [Authorize]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        if (Guid.TryParse(User.FindFirst(MoteeClaimTypes.Subject)?.Value, out Guid userId))
        {
            await refreshTokens.RevokeAllAsync(userId, cancellationToken);
        }

        return Ok<object?>(null, "Signed out.");
    }

    // Outside the rate limit, unlike the rest of this controller.
    //
    // The policy partitions by IP, because an anonymous caller has no other identity -
    // and in the countries this serves a whole office, or a whole city on a mobile
    // network, sits behind one carrier address. This route is called on every page load
    // by every open tab, so it spent the sign-in budget of everybody sharing that
    // address: a day of ordinary use produced seventy-six 429s and locked people out of
    // signing in. Nothing is unbounded by it - the route needs a valid token, which is
    // what bounds every other authenticated endpoint in the API.
    [HttpGet("me")]
    [ProducesResponseType<Tenant>(StatusCodes.Status200OK)]
    [Authorize]
    [DisableRateLimiting]
    public async Task<IActionResult> Me(CancellationToken cancellationToken)
    {
        string? Claim(string type) => User.FindFirst(type)?.Value;

        // Read live rather than from the token: onboarding completes mid-session, and
        // a 15-minute access token would keep routing the admin back into the wizard.
        Tenant? tenant = currentTenant.TenantId is Guid tenantId
            ? await tenants.FindAsync(tenantId, cancellationToken)
            : null;

        // Resolved from the levels they hold, not from the token. The role claim is a
        // label now — deriving permissions from it returned an empty matrix the moment
        // levels stopped being a single named role, and the frontend would have
        // rendered a UI with every action hidden.
        ResolvedPermissions held = Guid.TryParse(Claim(MoteeClaimTypes.Subject), out Guid userId)
            ? await userPermissions.ForAsync(userId, cancellationToken)
            : ResolvedPermissions.None;

        // Which parts of the product this company has. The permission check
        // applies the same state, so a module filtered out here is one whose
        // endpoints refuse — which is what keeps the sidebar from offering a
        // link to a 403.
        FeatureState features = await enabledFeatures.CurrentAsync(cancellationToken);

        return Ok(new CurrentUserResponse
        {
            UserId = Claim(MoteeClaimTypes.Subject) ?? string.Empty,
            Email = Claim(MoteeClaimTypes.Email) ?? string.Empty,
            TenantId = Claim(MoteeClaimTypes.TenantId),

            // From the tenant already read above, not from a claim: a company renamed
            // mid-session would otherwise keep its old name until the token expired.
            CompanyName = tenant?.Name,
            CompanyLogoUrl = await logos.UrlForAsync(tenant?.LogoFileId, cancellationToken),
            Role = Claim(MoteeClaimTypes.Role),
            EmployeeId = Claim(MoteeClaimTypes.EmployeeId),
            IsPlatformStaff = Claim(MoteeClaimTypes.IsPlatformStaff) == "true",
            OnboardingCompleted = tenant?.OnboardingCompletedAt is not null,
            OnboardingCompletedAt = tenant?.OnboardingCompletedAt,

            // The names behind the merge, so an admin asking why someone can delete
            // records gets an answer rather than a combined matrix.
            AccessLevels = held.LevelNames,

            // The owner bypasses every check, so the UI should not hide anything from
            // them on the strength of an empty matrix.
            IsOwner = held.IsOwner,

            // Filtered by what this company has switched on. An unfiltered
            // matrix would grant the UI a module whose endpoints refuse, and
            // the screen would render with every action failing rather than
            // not appearing.
            Permissions =
            [
                .. held.Permissions.Modules.Where(module => features.Allows(module.Module)),
            ],
            Scope = held.Permissions.Scope,

            EnabledModules = [.. FeatureCatalogue.Ids.Where(features.Enabled.Contains)],
            SidebarModules = [.. FeatureCatalogue.Ids.Where(features.ShowsInSidebar)],
        });
    }
}
