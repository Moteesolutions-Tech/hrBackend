using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// One person, several companies.
//
// The product's two rules were not expressible at the same time before this table
// existed, because a user row *was* a membership: users.tenant_id named the one company
// an account belonged to, and users.normalized_email is unique across the whole platform.
//
//   An email may be onboarded as an employee at several companies.
//   An email may register as a tenant exactly once.
//
// The first was refused by that index — and refused late, which was the worst part.
// Employee email is unique per tenant, so the employee record saved; account email is
// unique globally, so the invitation then refused. You could create the person and never
// invite them, which is what somebody onboarding a contractor already on Motee hit.
//
// This file is the guarantees of the table itself. The auth flow built on top of it —
// the chooser, switching company, inviting somebody who already has an account — is
// tested where those live.
[Collection(PostgresCollection.Name)]
public class TenantMembershipTests(PostgresFixture fixture)
{
    private async Task<(Guid TenantId, Guid UserId)> RegisterAsync(
        string company,
        string email)
    {
        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Okafor",
            Email = email,
            CompanyName = company,
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        return (registration.TenantId, registration.UserId);
    }

    // Memberships are read before a company is chosen, so the table sits outside the
    // tenant query filter. This context is unfiltered for the same reason.
    private MoteeDbContext Read() => fixture.CreateContext();

    [SkippableFact]
    public async Task RegisteringACompanyCreatesTheOwnersMembership()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        (Guid tenantId, Guid userId) = await RegisterAsync("Acme", "owner@acme.com");

        await using MoteeDbContext read = Read();

        TenantMembership membership = Assert.Single(
            await read.TenantMemberships.AsNoTracking().ToListAsync());

        Assert.Equal(userId, membership.UserId);
        Assert.Equal(tenantId, membership.TenantId);
        Assert.True(membership.IsOwner);
        Assert.Equal(MembershipStatus.Active, membership.Status);

        // The owner is an account rather than a member of staff, and that is per company
        // now rather than per account — which is what lets them be an employee elsewhere.
        Assert.Null(membership.EmployeeId);
    }

    // The rule the whole table exists for.
    [SkippableFact]
    public async Task OneAddressCanBelongToTwoCompanies()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        (Guid firstTenant, Guid userId) = await RegisterAsync("Acme", "ada@example.com");

        // A second company, and the same person joining it as staff rather than owner.
        Guid secondTenant = Guid.NewGuid();

        await using (MoteeDbContext seed = Read())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = secondTenant,
                Name = "Beta",
                Slug = $"beta-{secondTenant:N}",
                CountryCode = Domain.Common.CountryCode.Nigeria,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            seed.TenantMemberships.Add(new TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = secondTenant,
                IsOwner = false,
                Status = MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        await using MoteeDbContext read = Read();

        // One account, one password, two companies — which is the shape chosen over
        // separate accounts per company precisely so there is one place to reset.
        Assert.Single(await read.Users.AsNoTracking()
            .Where(user => user.Id == userId)
            .ToListAsync());

        List<Guid> theirs = await read.TenantMemberships.AsNoTracking()
            .Where(membership => membership.UserId == userId)
            .Select(membership => membership.TenantId)
            .ToListAsync();

        Assert.Equal(2, theirs.Count);
        Assert.Contains(firstTenant, theirs);
        Assert.Contains(secondTenant, theirs);
    }

    // The other rule, and the one that has to keep holding: an address registers a
    // company once.
    //
    // Asserted on what was created rather than on the response, because the response is
    // deliberately indistinguishable from a real registration — Succeeded stays true and
    // the owner is told by email instead. Any observable difference would itself be the
    // disclosure of which addresses are registered, which is what that path avoids. So
    // the guarantee to test is that nothing was written, not that the caller was told.
    [SkippableFact]
    public async Task OneAddressCannotRegisterTwoCompanies()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        await RegisterAsync("Acme", "owner@acme.com");

        RegisterTenantResult second = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Okafor",
            Email = "owner@acme.com",
            CompanyName = "Beta Industries",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(second.AlreadyRegistered);

        await using MoteeDbContext read = Read();

        // One company, not two — and still one account for the address.
        Assert.Single(await read.Tenants.AsNoTracking().ToListAsync());
        Assert.Single(await read.Users.AsNoTracking().ToListAsync());

        Assert.DoesNotContain(
            "Beta Industries",
            await read.Tenants.AsNoTracking().Select(tenant => tenant.Name).ToListAsync());
    }

    // Belonging twice to the same company is the mistake the table stops, as against
    // belonging to two companies which is the thing it allows. One unique index
    // separates them, so it is worth a test that it is the right one.
    [SkippableFact]
    public async Task TheSameAddressCannotJoinOneCompanyTwice()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        (Guid tenantId, Guid userId) = await RegisterAsync("Acme", "owner@acme.com");

        await using MoteeDbContext seed = Read();

        seed.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = tenantId,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => seed.SaveChangesAsync());
    }

    // The constraint that was ck_users_owner_is_not_an_employee, now asked per company.
    // In the database rather than one service, because it has to hold whichever path
    // tries — registration, invitation acceptance, an import, a fix at 2am.
    [SkippableFact]
    public async Task AnOwnerMembershipCannotAlsoBeAnEmployee()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        (Guid tenantId, _) = await RegisterAsync("Acme", "owner@acme.com");

        Guid otherUserId = Guid.NewGuid();

        await using MoteeDbContext seed = Read();

        seed.Users.Add(new ApplicationUser
        {
            Id = otherUserId,
            FirstName = "Bola",
            LastName = "Okafor",
            Email = "bola@acme.com",
            NormalizedEmail = "BOLA@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = otherUserId,
            TenantId = tenantId,

            // Both at once, which is the state the constraint forbids.
            IsOwner = true,
            EmployeeId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => seed.SaveChangesAsync());
    }

    // Suspending somebody at one company must leave the other alone. That is the reason
    // status is on the membership and not the account — a shared flag could not say it.
    [SkippableFact]
    public async Task SuspensionIsPerCompany()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await fixture.ResetAsync();

        (Guid firstTenant, Guid userId) = await RegisterAsync("Acme", "ada@example.com");

        Guid secondTenant = Guid.NewGuid();

        await using (MoteeDbContext seed = Read())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = secondTenant,
                Name = "Beta",
                Slug = $"beta-{secondTenant:N}",
                CountryCode = Domain.Common.CountryCode.Nigeria,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            seed.TenantMemberships.Add(new TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                TenantId = secondTenant,
                Status = MembershipStatus.Suspended,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await seed.SaveChangesAsync();
        }

        await using MoteeDbContext read = Read();

        List<TenantMembership> theirs = await read.TenantMemberships.AsNoTracking()
            .Where(membership => membership.UserId == userId)
            .ToListAsync();

        TenantMembership signable = Assert.Single(theirs, TenantMemberships.CanSignIn);

        Assert.Equal(firstTenant, signable.TenantId);
    }
}
