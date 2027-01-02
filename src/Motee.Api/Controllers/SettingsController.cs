using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Api.Http;
using Motee.Application.Settings;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

// Settings and configuration.
//
// Narrower than the screen, because most of that screen already had a backend
// and links to it: company holidays and blackout periods are leave policies,
// permissions are access levels, approvals are approval templates, and working
// patterns, holiday allowance, presence check-ins and deduction rules all live
// in the modules that own them. What was missing was anything that read the
// switches on the rest of it.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/settings")]
public class SettingsController(ISettingsService settings) : ApiControllerBase
{
    internal const string Module = "admin.settings";

    // Which parts of the product this company has switched on.
    //
    // The onboarding wizard has written these since it shipped and nothing had
    // ever read them, so a company could switch Training off in two places and
    // every training endpoint stayed open. The permission check reads them now.
    [HttpGet("modules")]
    [ProducesResponseType<ModuleSettings>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Modules(CancellationToken cancellationToken) =>
        Ok(await settings.ModulesAsync(cancellationToken));

    [HttpPut("modules")]
    [ProducesResponseType<ModuleSettings>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SaveModules(
        ModuleSettingsRequest request,
        CancellationToken cancellationToken) =>
        Respond(await settings.SaveModulesAsync(request, cancellationToken), "Modules updated.");

    [HttpGet("password-policy")]
    [ProducesResponseType<PasswordPolicyView>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> PasswordPolicy(CancellationToken cancellationToken) =>
        Ok(await settings.PasswordPolicyAsync(cancellationToken));

    // Company-wide reach, like the other company-wide rules. Found by the B19 sweep: a
    // password policy is the one setting here that decides how everybody signs in, and a
    // narrow grant on admin.settings could have loosened it for the whole company.
    [HttpPut("password-policy")]
    [ProducesResponseType<PasswordPolicyView>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> SavePasswordPolicy(
        PasswordPolicyRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await settings.SavePasswordPolicyAsync(request, cancellationToken),
            "Password policy saved.");

    // The holiday year cycles, derived from the day the company's year turns
    // over — which is the same turnover every leave balance computes against.
    [HttpGet("holiday-years")]
    [ProducesResponseType<HolidayYearSettings>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> HolidayYears(CancellationToken cancellationToken) =>
        Ok(await settings.HolidayYearsAsync(cancellationToken));

    // One turnover, not a list of cycles. Moving it moves which year everybody's
    // leave is filed under, which is why there is one number to get right rather
    // than a label, two dates and an active flag that can disagree with it.
    [HttpPut("holiday-year")]
    [ProducesResponseType<HolidayYearSettings>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SaveHolidayYear(
        HolidayYearRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await settings.SaveHolidayYearAsync(request, cancellationToken),
            "Holiday year updated.");

    // How thin a department may be left before the leave screens say something. A
    // warning and never a refusal, which is why it sits here rather than in the leave
    // policy beside the rules that do refuse.
    [HttpGet("leave-cover")]
    [ProducesResponseType<LeaveCoverSettings>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> LeaveCover(CancellationToken cancellationToken) =>
        Ok(await settings.LeaveCoverAsync(cancellationToken));

    [HttpPut("leave-cover")]
    [ProducesResponseType<LeaveCoverSettings>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SaveLeaveCover(
        LeaveCoverRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await settings.SaveLeaveCoverAsync(request, cancellationToken),
            "Leave cover updated.");

    // Which leavers hand over before they go. Read when an exit starts and stored on
    // that exit, so editing this governs the exits opened afterwards rather than putting
    // a gate in front of somebody whose last day is Friday.
    [HttpGet("exit-handover")]
    [ProducesResponseType<HandoverPolicyView>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> HandoverPolicy(CancellationToken cancellationToken) =>
        Ok(await settings.HandoverPolicyAsync(cancellationToken));

    [HttpPut("exit-handover")]
    [ProducesResponseType<HandoverPolicyView>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Edit)]
    public async Task<IActionResult> SaveHandoverPolicy(
        HandoverPolicyRequest request,
        CancellationToken cancellationToken) =>
        Respond(
            await settings.SaveHandoverPolicyAsync(request, cancellationToken),
            "Exit handover rule updated.");

    [HttpGet("subscription")]
    [ProducesResponseType<SubscriptionView>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Subscription(CancellationToken cancellationToken) =>
        Ok(await settings.SubscriptionAsync(cancellationToken));

    // The billing history. Empty until a payment provider writes a row, which is the
    // honest state rather than a missing endpoint — the account screen was blurred for
    // want of this, and SubscriptionView.InvoicesAvailable says which it is.
    [HttpGet("subscription/invoices")]
    [ProducesResponseType<IReadOnlyList<SubscriptionInvoiceDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Invoices(CancellationToken cancellationToken) =>
        Ok(await settings.InvoicesAsync(cancellationToken));

    // The rendered invoice.
    //
    // Answers with the stored file's id rather than the bytes, so an invoice is served
    // by the same path and the same checks as every other stored file instead of this
    // controller growing a second way to stream one.
    [HttpGet("subscription/invoices/{id:guid}/download")]
    [ProducesResponseType<InvoiceDownloadDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> InvoiceDownload(Guid id, CancellationToken cancellationToken)
    {
        Guid? fileId = await settings.InvoiceDocumentAsync(id, cancellationToken);

        // The same answer for "no such invoice" and "nothing has rendered one yet" would
        // be wrong here: the first is a mistake, the second is a state the screen should
        // explain. So they differ.
        if (fileId is not Guid file)
        {
            return Failure<InvoiceDownloadDto>(
                MoteeStatusCodes.NotFound,
                "There is no document for that invoice yet.");
        }

        return Ok(new InvoiceDownloadDto { FileId = file });
    }

    private IActionResult Respond<T>(SettingsResult<T> result, string message) =>
        result.Succeeded
            ? Ok(result.Value!, message)
            : Failure<T>(StatusFor(result.Outcome), MessageFor(result));

    internal static string StatusFor(SettingsOutcome outcome) => outcome switch
    {
        SettingsOutcome.NotFound => MoteeStatusCodes.NotFound,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor<T>(SettingsResult<T> result) => result.Outcome switch
    {
        SettingsOutcome.NotFound => "Company not found.",
        _ => result.Refusal switch
        {
            SettingsRefusal.TurnoverNotADate =>
                "The holiday year has to start on a real date — a month from 1 to 12 and a "
                + "day that month has.",
            SettingsRefusal.UnknownFeature => "One of those modules does not exist.",
            SettingsRefusal.UnknownTimeZone => "That is not a time zone we recognise.",
            SettingsRefusal.UnknownLanguage => "That is not a language we offer.",
            SettingsRefusal.TooManyHandoverRules =>
                $"A handover rule can have at most {Motee.Domain.Offboarding.HandoverPolicy.MaxRules} "
                + $"entries of {Motee.Domain.Offboarding.HandoverPolicy.MaxRuleLength} characters.",
            SettingsRefusal.CoverRatioOutOfRange =>
                "The share of a department that has to stay at work must be above 0 and no "
                + "more than 1 — 0.75 for three quarters.",
            _ => "That change was not accepted.",
        },
    };
}

// The stored file holding an invoice, for the client to fetch through the files
// endpoint. A redirect would be simpler and worse: the file endpoint applies its own
// checks, and a redirect that skipped them would be a second way to reach a file.
public sealed record InvoiceDownloadDto
{
    public required Guid FileId { get; init; }
}
