using Microsoft.EntityFrameworkCore;
using Motee.Application.Notifications;
using Motee.Application.Tenancy;
using Motee.Domain.Common;
using Motee.Domain.Expenses;
using Motee.Domain.Notifications;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Expenses;

// Tells somebody what happened to the claim they filed.
//
// Nothing did, and the gap was wider than it looks. The approvals engine tells the
// approver there is something to decide, and the observer next door moves the claim's
// status when they decide it — but the person who is owed the money heard nothing at
// either end. A rejection reached them as silence, which the lifecycle's own comment
// already said was the problem with not following the chain: "a refusal reached the
// filer as silence".
//
// Four moments, one kind. Approved, rejected, returned and paid are the same wish from
// the filer's side — "what happened to my claim" — and four switches for one wish is
// three too many. The same reasoning LeaveDecided is built on.
//
// Re-raised rather than deduplicated, because approved and paid are two things that
// happen to one claim and the second is the one the filer is actually waiting for.
// Taking back the previous notice first means the bell carries one live row per claim,
// always saying the latest thing.
internal sealed class ExpenseNotices(
    MoteeDbContext dbContext,
    INotificationService notifications,
    ICurrentTenant currentTenant)
{
    public const string Subject = "expense-claim";

    public async Task OnDecidedAsync(
        ExpenseClaim claim,
        ExpenseDecision decision,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        if (currentTenant.TenantId is not Guid tenantId)
        {
            return;
        }

        try
        {
            if (await UserOfAsync(claim.EmployeeId, cancellationToken) is not Guid userId)
            {
                return;
            }

            await notifications.ClearAsync(
                NotificationKind.ExpenseDecided, claim.Id, null, cancellationToken);

            string what = Reference(claim);

            await notifications.RaiseAsync(
                new RaiseNotificationRequest
                {
                    TenantId = tenantId,
                    UserId = userId,
                    Kind = NotificationKind.ExpenseDecided,
                    Severity = decision switch
                    {
                        ExpenseDecision.Approved => NotificationSeverity.Success,
                        ExpenseDecision.Paid => NotificationSeverity.Success,
                        _ => NotificationSeverity.Warning,
                    },
                    Title = decision switch
                    {
                        ExpenseDecision.Approved => $"Expense claim approved: {what}",
                        ExpenseDecision.Rejected => $"Expense claim rejected: {what}",
                        ExpenseDecision.Returned => $"Expense claim sent back: {what}",
                        _ => $"Expense claim paid: {what}",
                    },
                    Body = Body(claim, decision, reason),

                    // The filer's own screen. The console's claim page is behind
                    // time-payroll.expenses, which somebody filing a claim has no
                    // reason to hold.
                    Href = ClientRoutes.MyClaim(claim.Id),
                    SubjectType = Subject,
                    SubjectId = claim.Id,
                },
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The decision is already committed. A bell that can fail an approval is the
            // worse trade: see HelpdeskNotices.
        }
    }

    // The approver's own words where there are any, because that is what the filer is
    // entitled to be told — a claim sent back without a reason is a claim nobody can fix.
    private static string Body(ExpenseClaim claim, ExpenseDecision decision, string? reason)
    {
        string money = $"{claim.Currency} {claim.Amount:N2}";

        string opening = decision switch
        {
            ExpenseDecision.Approved => $"Your claim for {money} was approved.",
            ExpenseDecision.Rejected => $"Your claim for {money} was rejected.",
            ExpenseDecision.Returned =>
                $"Your claim for {money} was sent back for changes.",
            _ => $"Your claim for {money} has been paid.",
        };

        return string.IsNullOrWhiteSpace(reason) ? opening : $"{opening} {reason.Trim()}";
    }

    // The claim's own reference where finance gave it one, and its title otherwise.
    private static string Reference(ExpenseClaim claim) =>
        string.IsNullOrWhiteSpace(claim.Reference)
            ? claim.Title
            : claim.Reference.Trim();

    private async Task<Guid?> UserOfAsync(Guid employeeId, CancellationToken cancellationToken)
    {
        // Filtered by tenant explicitly: memberships sit outside the global filter, and
        // every unfiltered read of this table has turned out to be a bug.
        Guid found = await dbContext.TenantMemberships
            .AsNoTracking()
            .Where(membership => membership.TenantId == currentTenant.TenantId
                && membership.EmployeeId == employeeId
                && membership.Status == Domain.Tenants.MembershipStatus.Active)
            .Select(membership => membership.UserId)
            .FirstOrDefaultAsync(cancellationToken);

        return found == Guid.Empty ? null : found;
    }
}

// What happened to a claim, from the filer's side.
//
// Deliberately not ExpenseStatus. Approved and Reimbursed are statuses; "sent back" is
// a draft with a flag on it, and a rejection arriving from the chain and one entered by
// hand are the same news. This names the four things the filer hears about and nothing
// else.
internal enum ExpenseDecision
{
    Approved,
    Rejected,
    Returned,
    Paid,
}
