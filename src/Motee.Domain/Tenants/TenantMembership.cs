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
    public static bool CanSignIn(TenantMembership membership) =>
        membership.Status == MembershipStatus.Active;

    // The rule that was ck_users_owner_is_not_an_employee, now asked per company.
    //
    // Enforced in the database too. It has to hold whichever path tries — registration,
    // invitation acceptance, an import, a hand-written fix at 2am.
    public static bool IsCoherent(TenantMembership membership) =>
        !(membership.IsOwner && membership.EmployeeId is not null);
}
