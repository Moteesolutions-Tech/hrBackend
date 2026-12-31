using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Motee.Api.Contracts;
using Motee.Application.Community;

namespace Motee.Api.Controllers;

// Congratulating a colleague on a birthday, an anniversary or a first day.
//
// [Authorize] rather than a module grant, exactly as posting and liking are: a company
// where only HR can wish somebody a happy birthday is not a company anybody wants to
// work at, and everybody has a birthday.
//
// The occasions themselves come from GET /calendar, which derives them from start dates
// and dates of birth. This route carries only what the calendar cannot know — who has
// already said something.
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/congratulations")]
public class CongratulationsController(ICongratulationService congratulations) : ApiControllerBase
{
    // Keyed by the calendar's own celebration id, so the client joins the two without a
    // second format to keep in step.
    [HttpGet]
    [Authorize]
    [ProducesResponseType<IReadOnlyList<CongratulationTallyDto>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Tally(
        [FromQuery] DateOnly from,
        [FromQuery] DateOnly to,
        CancellationToken cancellationToken) =>
        to < from
            ? Failure<IReadOnlyList<CongratulationTallyDto>>(
                MoteeStatusCodes.InvalidRequest, "The end of the window is before its start.")
            : Ok(await congratulations.TallyAsync(from, to, cancellationToken));

    [HttpPost]
    [Authorize]
    [ProducesResponseType<CongratulationTallyDto>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Send(
        CongratulationRequest request,
        CancellationToken cancellationToken)
    {
        CongratulationResult result = await congratulations.SendAsync(request, cancellationToken);

        return result.Succeeded
            ? Ok(result.Tally!, "Congratulations sent.")
            : Failure<CongratulationTallyDto>(
                StatusFor(result.Outcome), MessageFor(result.Outcome));
    }

    private static string StatusFor(CongratulationOutcome outcome) => outcome switch
    {
        CongratulationOutcome.PersonNotFound => MoteeStatusCodes.NotFound,
        CongratulationOutcome.NoEmployeeRecord or CongratulationOutcome.NotYourOwnOccasion =>
            MoteeStatusCodes.Forbidden,
        CongratulationOutcome.AlreadySent => MoteeStatusCodes.Conflict,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    private static string MessageFor(CongratulationOutcome outcome) => outcome switch
    {
        CongratulationOutcome.PersonNotFound => "That person does not work here.",

        // The account owner is permanently in this state: they run the company rather
        // than work there, so they have no colleague relationship to send one from.
        CongratulationOutcome.NoEmployeeRecord =>
            "Only somebody with an employee record can congratulate a colleague.",
        CongratulationOutcome.NotYourOwnOccasion => "You cannot congratulate yourself.",
        CongratulationOutcome.AlreadySent => "You have already sent this one.",
        CongratulationOutcome.MessageTooLong =>
            $"Keep the message to {Motee.Domain.Community.Celebrations.LongestMessage:N0} "
            + "characters or fewer.",
        CongratulationOutcome.NotYet => "That date has not come round yet.",
        _ => "Could not send the congratulations.",
    };
}
