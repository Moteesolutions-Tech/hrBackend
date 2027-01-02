namespace Motee.Domain.Leave;

// Whether a department can spare somebody.
//
// The arithmetic moved here from the browser, where it ran against a hardcoded ratio and
// a headcount the client assembled from whatever employees it had already loaded. Two
// problems with that: a company could not change the ratio, and the answer depended on
// which page the screen happened to be showing.
//
// Deliberately the same arithmetic rather than a better one. The frontend has been
// showing these warnings for months and people have learned what they mean; quietly
// changing where the line falls would move every warning in the product at once. If the
// rounding is to change, it should change as its own decision.
public static class LeaveCoverage
{
    // What a company gets if it has never said. The figure the browser used, so nobody's
    // warnings move on the day this ships.
    public const decimal DefaultMinimumAtWorkRatio = 0.75m;

    // Somebody has to be at work. A ratio of zero would let a whole department book the
    // same fortnight with nothing said, and one above 1 can never be satisfied.
    public static bool IsValidRatio(decimal ratio) => ratio is > 0m and <= 1m;

    // Rounded up, so "75% of four people" is three and not two and a half. Up rather than
    // down on purpose: the ratio is a floor, and rounding a floor down lowers it.
    public static int MinimumAtWork(int teamSize, decimal ratio) =>
        teamSize <= 0 ? 0 : (int)Math.Ceiling(teamSize * ratio);

    // How many would still be in if this request were approved — everybody already off
    // over the same days, plus the person asking.
    //
    // Never below zero. More people can be off than the department has members, because
    // somebody off sick long-term is still counted in the headcount, and "would leave
    // only -1 of 3 available" reads as a bug rather than as a warning. Clamping cannot
    // change whether the warning fires: it only raises the figure, and when the raw
    // figure is negative the clamped nought is still under any minimum a department of
    // one or more has.
    public static int AtWorkIfApproved(int teamSize, int alreadyOff) =>
        Math.Max(0, teamSize - (alreadyOff + 1));

    // A warning, not a refusal. The company may well approve it anyway — a department of
    // three cannot keep 75% at work while anybody is off at all, and that is a fact about
    // small teams rather than a reason to refuse their leave.
    public static bool WouldBeShortStaffed(int teamSize, int alreadyOff, decimal ratio) =>
        teamSize > 0
        && AtWorkIfApproved(teamSize, alreadyOff) < MinimumAtWork(teamSize, ratio);
}
