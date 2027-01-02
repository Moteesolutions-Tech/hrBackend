using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Authorization;
using Motee.Api.Contracts;
using Motee.Application.Sickness;
using Motee.Domain.Authorization;

namespace Motee.Api.Controllers;

// What an absence is paid, and what a month of them costs payroll.
//
// Its own controller rather than more of SicknessController, because the two reads are
// gated on different modules and that is the whole point.
//
// Both money reads sit behind employee.pay, not time-payroll.sickness. Holding the
// sickness module lets a line manager see that somebody is off; it does not let them read
// what the company pays them, and "five days at £100" states a salary as plainly as the
// salary screen does. employee.pay is how every other read of somebody's pay is gated
// here, and it deliberately excludes Line Manager and HR Manager — this follows that rule
// rather than inventing a second answer to the same question.
//
// Not Export, tempting though it is for a download: Finance holds employee.pay without
// Export, and Finance is precisely who runs a payroll export. Gating on the action would
// have answered 403 to the person the endpoint is for.
//
// The rates are a different kind of thing — statutory figures, not anybody's pay — so they
// stay on the sickness module with the rest of its settings: read with the module, changed
// only with Administer across the whole company. A branch manager adjusting the national
// rate is not something that should be possible.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/sickness")]
public class SickPayController(ISickPayService sickPay) : ApiControllerBase
{
    private const string Module = "time-payroll.sickness";

    // What somebody is paid, which is not the same question as whether they are off.
    private const string PayModule = "employee.pay";

    // One absence, day by day: what each day paid, which step it fell in, and why.
    [HttpGet("{id:guid}/pay")]
    [ProducesResponseType<AbsenceSickPayDto>(StatusCodes.Status200OK)]
    [RequiresPermission(PayModule, PermissionAction.View)]
    public async Task<IActionResult> ForAbsence(Guid id, CancellationToken cancellationToken)
    {
        AbsenceSickPayDto? pay = await sickPay.ForAbsenceAsync(id, Caller(), cancellationToken);

        // Not found for an absence out of reach, the same answer as one that does not
        // exist: telling somebody an id is real is itself a fact about their sickness.
        return pay is null
            ? Failure<AbsenceSickPayDto>(MoteeStatusCodes.NotFound, "Absence not found.")
            : Ok(pay);
    }

    // A pay period for everybody the caller can see. Defaults to the month containing
    // today, which is the period somebody running payroll means when they name none.
    [HttpGet("pay")]
    [ProducesResponseType<SickPayPeriodDto>(StatusCodes.Status200OK)]
    [RequiresPermission(PayModule, PermissionAction.View)]
    public async Task<IActionResult> ForPeriod(
        [FromQuery] SickPayPeriodQuery query,
        CancellationToken cancellationToken) =>
        Ok(await sickPay.ForPeriodAsync(query, Caller(), cancellationToken));

    // The statutory rates, newest first.
    [HttpGet("statutory-rates")]
    [ProducesResponseType<IReadOnlyList<StatutorySickPayRateDto>>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.View)]
    public async Task<IActionResult> Rates(CancellationToken cancellationToken) =>
        Ok(await sickPay.RatesAsync(cancellationToken));

    // Records one version, or corrects the one already starting on that day. Rates change
    // by statute every April, and waiting for a release to pay the new figure is not an
    // option — which is the whole reason they are stored rather than compiled in.
    [HttpPut("statutory-rates")]
    [ProducesResponseType<StatutorySickPayRateDto>(StatusCodes.Status200OK)]
    [RequiresPermission(Module, PermissionAction.Administer, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> SaveRate(
        [FromBody] StatutorySickPayRateRequest request,
        CancellationToken cancellationToken)
    {
        StatutorySickPayRateResult result = await sickPay.SaveRateAsync(
            request, cancellationToken);

        return result.Succeeded
            ? Ok(result.Rate!)
            : Failure<StatutorySickPayRateDto>(
                MoteeStatusCodes.InvalidRequest,
                result.Offending switch
                {
                    "weeklyRate" => "The weekly rate cannot be less than nothing.",
                    "waitingDays" =>
                        "Waiting days and linking days cannot be less than nothing.",
                    "maxWeeks" => "Statutory pay has to run for at least one week.",
                    "lowerEarningsLimit" =>
                        "The lower earnings limit cannot be less than nothing.",
                    _ => "The earnings cap has to be between 1 and 100 per cent.",
                });
    }

    [HttpDelete("statutory-rates/{rateId:guid}")]
    [RequiresPermission(Module, PermissionAction.Administer, MinimumScope = DataScopeKind.All)]
    public async Task<IActionResult> DeleteRate(Guid rateId, CancellationToken cancellationToken) =>
        await sickPay.DeleteRateAsync(rateId, cancellationToken)
            ? NoContent()
            : Failure<object>(MoteeStatusCodes.NotFound, "Rate not found.");
}
