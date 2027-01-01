using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Api.Http;
using Motee.Application.Company;
using Motee.Domain.Authorization;
using Motee.Domain.Company;

namespace Motee.Api.Controllers;

// The company's own record: who it is, the paperwork proving it, and the shape
// of the organisation.
//
// Most of what the screen shows is read from whatever already owns it — the
// address from the branch marked Headquarters, the headcount from the
// employees, the pinned notice from the announcements module, the org chart
// from reporting lines. Only the verification needed a table.
//
// The permission key for this has existed since the matrix shipped with nothing
// behind it: there were no company endpoints at all.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/company")]
public class CompanyController(
    ICompanyService company,
    ICompanyVerificationService verification) : ApiControllerBase
{
    internal const string Module = "organization.company";

    [HttpGet]
    [ProducesResponseType<CompanyProfileDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Profile(CancellationToken cancellationToken) =>
        Ok(await company.ProfileAsync(cancellationToken));

    [HttpPut]
    [ProducesResponseType<CompanyProfileDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SaveProfile(
        CompanyProfileRequest request,
        CancellationToken cancellationToken) =>
        Respond(await company.SaveProfileAsync(request, cancellationToken), "Profile saved.");

    // Derived from reporting lines, with every top-of-chain person returned
    // rather than one. The screen renders from a single root, so a company with
    // two people at the top loses half its chart — and a reporting line that
    // loops recurses until the browser gives up.
    //
    // Self-service rather than gated on organization.structure. There is an
    // employee route for this — company/org-chart — and an employee does not
    // hold that grant, so gating it there made the chart unreachable by the
    // people it is mostly for. Nothing here is private either: a name, a job
    // title, a department and who somebody reports to are all on the staff
    // directory already, and withholding the shape of the company from the
    // people inside it protects nothing.
    [HttpGet("org-chart")]
    [ProducesResponseType<OrgChartView>(StatusCodes.Status200OK)]
    [RequiresEmployee]
    public async Task<IActionResult> OrgChart(
        [FromQuery] int? maxLevel,
        CancellationToken cancellationToken) =>
        Ok(await company.OrgChartAsync(maxLevel, cancellationToken));

    // The notice pinned to the profile. Read from the announcements module,
    // which already has pinning — a second place to store one company notice
    // would be a second notice.
    [HttpGet("notice")]
    [ProducesResponseType<PinnedNoticeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Notice(CancellationToken cancellationToken)
    {
        PinnedNoticeDto? notice = await company.PinnedNoticeAsync(cancellationToken);

        // Null is an answer, not a failure: a company with nothing pinned is
        // the ordinary case, and a 404 would read as a broken endpoint.
        return Ok(notice);
    }

    // Setting or clearing it. Until this existed the notice could be read and not
    // changed, so the screen held its text in component state and nothing survived a
    // refresh. An empty body clears it.
    [HttpPut("notice")]
    [ProducesResponseType<PinnedNoticeDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SaveNotice(
        PinnedNoticeRequest request,
        CancellationToken cancellationToken)
    {
        CompanyResult<PinnedNoticeDto?> result =
            await company.SavePinnedNoticeAsync(request, cancellationToken);

        if (!result.Succeeded)
        {
            return Failure<PinnedNoticeDto?>(MoteeStatusCodes.NotFound, "Company not found.");
        }

        return Ok(
            result.Value,
            result.Value is null ? "Company notice cleared." : "Company notice saved.");
    }

    // ── logo ───────────────────────────────────────────────────────────────

    // Pointing the company at a logo it has already uploaded.
    //
    // Two steps, matching the avatar and the verification certificate: the bytes go to
    // POST /files with purpose companyLogo, which applies the 2 MB / PNG-JPEG-WebP rule
    // and sniffs the magic bytes, and this records which file is the logo. The frontend
    // already uploads that way — the company profile screen has had the button since
    // before there was anywhere for it to send to.
    //
    // Behind the same organization.company Edit grant as the rest of the profile, because
    // a logo is part of how the company presents itself and the screen that holds it
    // already carries that permission.
    [HttpPut("logo")]
    [ProducesResponseType<CompanyProfileDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SetLogo(
        CompanyLogoRequest request,
        CancellationToken cancellationToken) =>
        Respond(await company.SetLogoAsync(request, cancellationToken), "Logo updated.");

    // The stored file is left to the nightly sweep rather than deleted here, so a logo
    // removed by mistake is recoverable for thirty days.
    [HttpDelete("logo")]
    [ProducesResponseType<CompanyProfileDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> RemoveLogo(CancellationToken cancellationToken) =>
        Respond(await company.RemoveLogoAsync(cancellationToken), "Logo removed.");

    // ── verification ───────────────────────────────────────────────────────

    [HttpGet("verification")]
    [ProducesResponseType<IReadOnlyList<VerificationDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Verification(CancellationToken cancellationToken) =>
        Ok(await verification.AllAsync(cancellationToken));

    [HttpPut("verification/{kind}")]
    [ProducesResponseType<VerificationDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SaveVerification(
        VerificationKind kind,
        VerificationDetailsRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await verification.SaveDetailsAsync(kind, request, cancellationToken),
            "Details saved.");

    // The company hands it over; it cannot mark its own paperwork verified. The
    // review route is on the platform controller, where Motee staff reach it.
    [HttpPost("verification/{kind}/submit")]
    [ProducesResponseType<VerificationDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Submit(
        VerificationKind kind,
        CancellationToken cancellationToken) =>
        Respond(await verification.SubmitAsync(kind, cancellationToken), "Submitted for review.");

    // Back to draft, so the number or the certificate can be corrected. The way
    // out of a rejection, and the way to pull back a submission nobody has
    // picked up yet.
    [HttpPost("verification/{kind}/withdraw")]
    [ProducesResponseType<VerificationDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> Withdraw(
        VerificationKind kind,
        CancellationToken cancellationToken) =>
        Respond(
            await verification.WithdrawAsync(kind, cancellationToken),
            "Reopened for correction.");

    private IActionResult Respond<T>(CompanyResult<T> result, string message) =>
        result.Succeeded
            ? Ok(result.Value!, message)
            : Failure<T>(StatusFor(result.Outcome), MessageFor(result));

    internal static string StatusFor(CompanyOutcome outcome) => outcome switch
    {
        CompanyOutcome.NotFound => MoteeStatusCodes.NotFound,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    internal static string MessageFor<T>(CompanyResult<T> result) => result.Outcome switch
    {
        CompanyOutcome.NotFound => "Not found.",
        _ => result.Refusal switch
        {
            VerificationRefusal.NumberRequired =>
                "Enter the registration number before submitting.",
            VerificationRefusal.DocumentRequired =>
                "Attach the certificate before submitting — a submission with nothing "
                + "attached is a reviewer being asked to verify a blank form.",
            VerificationRefusal.NotEditableNow =>
                "This has already been submitted. Withdraw it first to change the details.",
            VerificationRefusal.StageNotReachable => "That is not a move this record can make.",
            VerificationRefusal.ReasonRequired => "Say why it was rejected.",
            VerificationRefusal.NotReviewable => "Only Motee staff can review a verification.",
            VerificationRefusal.AddressTooLong =>
                "That address is too long. Keep it to 500 characters.",
            VerificationRefusal.LogoFileNotFound =>
                "That file is not one of this company's uploads.",
            VerificationRefusal.NotALogo =>
                "That file is not a logo. Upload the image with purpose companyLogo and "
                + "send the id it gives back.",
            _ => "That change was not accepted.",
        },
    };
}
