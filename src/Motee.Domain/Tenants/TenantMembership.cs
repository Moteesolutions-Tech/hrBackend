using Motee.Domain.Common;

namespace Motee.Domain.Tenants;

// Whether somebody still belongs at a company.
//
// Per membership rather than per account, which is the point: suspending a contractor at
// one client must leave their job at the other alone, and a shared account flag could not
// say that.
public enum MembershipStatus
{
    Active,

    // Barred from signing in here for now, by an administrator rather than by failed
    // attempts. Distinct from Suspended by intent: this is "while we look into it", and
    // it is expected to be lifted.
    //
    // Deliberately not Identity's lockout, which is one flag on the account and would
    // therefore bar the address at every company it works for.
    Locked,

    // Signs in, and holds nothing. They reach their own profile and their own documents
    // and every permission check fails, which is the state for somebody who must keep
    // their self-service while an investigation runs.
    //
    // The only one of the three that can still sign in — see CanSignIn below.
    Restricted,

    // Kept rather than deleted. "Who used to have access here" is a question auditors
    // ask, and a deleted row answers it with silence.
    Suspended,
}

// One account's place at one company.
//
// This is the row that used to be three columns on users — tenant_id, employee_id,
// is_owner — and moving them here is what makes the product's two rules expressible at
// the same time:
//
//   An address may be an employee at several companies.
//   An address may own exactly one.
//
// Before, a user row *was* the membership, so the globally unique email index meant one
// address existed once on the whole platform. Onboarding somebody already employed
// elsewhere on Motee created their employee record and then refused to invite them,
// because employee email is unique per tenant while account email is unique globally.
//
// Identity stays one row per address — one password, one set of credentials, one place to
// reset — and everything that was ever per-company lives here.
// Deliberately **not** ITenantScoped, unlike almost everything else that carries a
// TenantId.
//
// ITenantScoped earns an automatic query filter on the current tenant, and that would be
// a category error here: this table is the mapping *between* users and tenants, so the
// reads that matter happen before a tenant is chosen. The chooser has to list every
// company an account belongs to while the current tenant is still nothing — filtered,
// it would return an empty list and sign nobody in anywhere.
//
// ApplicationUser is not tenant-scoped for the same reason: login finds the account by
// address before it knows which company is involved. Identity and the mapping onto
// companies both sit outside the filter; everything past the mapping sits inside it.
//
// The cost is that per-company reads have to say so. "This account's membership here"
// filters on TenantId explicitly, and that is the one thing to get right when adding a
// read — see TenantMemberships.Of, which is the only place that should be doing it.
public class TenantMembership
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid UserId { get; set; }

    // Who they are at this company. Null for the owner, who is an account rather than a
    // member of staff, and null for somebody invited whose record is not attached yet.
    //
    // The same person has a different employee record at each company, which is why this
    // could never have lived on the account.
    public Guid? EmployeeId { get; set; }

    // The permission bypass, scoped to this company. Somebody can own one and be an
    // ordinary employee at another; the bypass applies only where they own.
    public bool IsOwner { get; set; }

    public MembershipStatus Status { get; set; } = MembershipStatus.Active;

    // Why it is not Active, as the administrator wrote it. Cleared on returning to
    // Active: a stale reason beside a working account reads as a current restriction.
    //
    // Required by the service for every state but Active. "Ben cannot sign in" with no
    // reason is a question for whoever set it, who has usually left.
    public string? StatusReason { get; set; }

    // Who set it and when. The account itself records neither, and an access change
    // nobody is accountable for is the kind an audit asks about first.
    public Guid? StatusChangedByUserId { get; set; }

    public DateTimeOffset? StatusChangedAt { get; set; }

    // What employment shut, and what to put back if it is ever reopened. Null means
    // employment did not shut this account, and so has no business reopening it.
    //
    // Without the pair of them, reopening was "set it to Active", which handed access to
    // whoever happened to be suspended: an administrator's revocation was lifted by
    // anybody saving the employee as Active, and somebody deliberately Restricted came
    // back with the restriction gone and the reason for it overwritten.
    //
    // Cleared by any administrator acting on this row — see TenantUserService — because
    // from that moment the status is theirs and what employment meant to restore is a
    // stale note about an older decision.
    public MembershipStatus? ClosedFromStatus { get; set; }

    public string? ClosedFromReason { get; set; }

    // Where the chooser puts them first. Not a setting anybody edits — just where they
    // were last, so the ordinary case of one real job and one dormant membership stops
    // asking after the first time.
    public DateTimeOffset? LastSelectedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public static class TenantMemberships
{
    // The one narrowing this table needs, written once so no read invents its own.
    //
    // Because TenantMembership is outside the tenant query filter — see the comment on
    // the type — a read that wants "here" has to say "here". This is that, and it is the
    // only shape a per-company read should take.
    public static IQueryable<TenantMembership> Of(
        IQueryable<TenantMembership> memberships,
        Guid userId,
        Guid tenantId) =>
        memberships.Where(membership =>
            membership.UserId == userId && membership.TenantId == tenantId);

    // Whether this membership can be signed in to at all.
    //
    // Suspension is per company, so a suspended membership is skipped by the chooser
    // while the account and its other companies carry on working.
    //
    // Restricted signs in. That is the whole difference between it and Locked: a
    // restricted person keeps their own profile, their documents and their payslips and
    // holds no permission over anybody else — which is useless if they cannot get in.
    // Grants are refused separately, in UserPermissions.
    public static bool CanSignIn(TenantMembership membership) =>
        membership.Status is MembershipStatus.Active or MembershipStatus.Restricted;

    // Whether this membership grants anything beyond self-service.
    //
    // Only Active. Kept beside CanSignIn because the two differ on exactly one state and
    // a reader needs to see that they do.
    public static bool Grants(TenantMembership membership) =>
        membership.Status == MembershipStatus.Active;

    // The rule that was ck_users_owner_is_not_an_employee, now asked per company.
    //
    // Enforced in the database too. It has to hold whichever path tries — registration,
    // invitation acceptance, an import, a hand-written fix at 2am.
    public static bool IsCoherent(TenantMembership membership) =>
        !(membership.IsOwner && membership.EmployeeId is not null);
}
