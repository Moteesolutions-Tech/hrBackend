using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Motee.Application.Common;
using Motee.Domain.Common;
using Motee.Domain.Settings;
using Motee.Domain.Tenants;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Integration;

namespace Motee.Tests.Api;

// Asking for more rows than the API will serve.
//
// PagedQuery clamped silently: a request for 500 rows came back with 200 and a 200 OK.
// The reports screen asks for 500, so every report over 200 rows was quietly truncated
// and read as complete. Silent truncation is the worst of the options because the
// response looks right — a refusal is visible, a smaller page is visible, a short answer
// labelled as the whole answer is not.
//
// At the API layer deliberately. The clamp still happens inside PagedQuery, as a floor
// under internal callers that page from code, so a service test cannot tell the two
// behaviours apart. What changed is the wire boundary, and this is where it lives.
[Collection(PostgresCollection.Name)]
public class PageSizeCapTests(PostgresFixture fixture)
{
    private Guid _tenantId;
    private Guid _userId;

    // No access level, so the only thing letting this caller near any of these endpoints
    // is the self-service floor. That is enough: what is under test runs before the
    // action and does not care what they hold.
    private async Task<ApiFactory> ArrangeAsync()
    {
        await fixture.ResetAsync();

        _tenantId = Guid.NewGuid();
        _userId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant
            {
                Id = _tenantId,
                Name = "Acme",
                Slug = $"acme-{_tenantId:N}",
                CountryCode = CountryCode.Nigeria,

                // Everything switched on. The permission handler asks whether the module
                // is enabled before it asks anything about permissions, so a bare tenant
                // answers 403 on half of these and the test would pass for the wrong
                // reason.
                Settings = new TenantSettings
                {
                    EnabledModules = [.. FeatureCatalogue.All.Select(feature => feature.Id)],
                },
            });

            await seed.SaveChangesAsync();
        }

        await using (MoteeDbContext scoped = fixture.CreateContext(_tenantId))
        {
            scoped.Users.Add(new ApplicationUser
            {
                Id = _userId,
                FirstName = "Owner",
                LastName = "Okafor",
                Email = "owner@acme.com",
                NormalizedEmail = "OWNER@ACME.COM",
                EmailConfirmed = true,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            // Ties this account to the company: ICurrentEmployee reads the membership.
            scoped.TenantMemberships.Add(new Motee.Domain.Tenants.TenantMembership
            {
                Id = Guid.NewGuid(),
                UserId = _userId,
                TenantId = _tenantId,
                Status = Motee.Domain.Tenants.MembershipStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
            });

            await scoped.SaveChangesAsync();
        }

        return new ApiFactory(fixture.ConnectionString!)
        {
            ActingAs = _userId,
            ActingTenant = _tenantId,
            ActingEmployee = Guid.NewGuid(),
        };
    }

    private static async Task<string> MessageOf(HttpResponseMessage response)
    {
        JsonElement envelope = await response.Content.ReadFromJsonAsync<JsonElement>();

        return envelope.TryGetProperty("message", out JsonElement message)
            ? message.GetString() ?? string.Empty
            : string.Empty;
    }

    // ── a request in the body ───────────────────────────────────────────────

    // POST /reports/run is the one the frontend sends 500 on.
    [SkippableFact]
    public async Task AReportRunAskingForMoreThanTheCapIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient().PostAsJsonAsync(
            "/api/v1/reports/run",
            new { dataset = "employees", pageSize = 500 });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        string message = await MessageOf(response);

        // Both numbers in the message: the limit, so the client knows what to send
        // instead, and what they asked for, so they can see this is about their own
        // request rather than a generic validation failure.
        Assert.Contains(PagedQuery.MaxPageSize.ToString(), message, StringComparison.Ordinal);
        Assert.Contains("500", message, StringComparison.Ordinal);
        Assert.Contains("pageSize", message, StringComparison.OrdinalIgnoreCase);
    }

    // The cap itself is served. An off-by-one would refuse the largest page the API
    // offers, which is exactly what a client settles on after being refused once.
    //
    // Not 200, because this caller holds no permissions and so reads no dataset. What
    // matters is that the request was answered on its merits instead of being turned
    // away at the boundary.
    [SkippableFact]
    public async Task AReportRunAtTheCapIsNotRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient().PostAsJsonAsync(
            "/api/v1/reports/run",
            new { dataset = "employees", pageSize = PagedQuery.MaxPageSize });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain(
            "pageSize", await MessageOf(response), StringComparison.OrdinalIgnoreCase);
    }

    // ── a request in the query string ───────────────────────────────────────

    // Most paged endpoints bind a query record from the query string rather than taking
    // a body, so the check has to see both.
    [SkippableFact]
    public async Task AQueryStringPageSizeOverTheCapIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync("/api/v1/learning/courses?pageSize=1000");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("1000", await MessageOf(response), StringComparison.Ordinal);
    }

    // And two endpoints take page and pageSize as loose integers rather than as a bound
    // query record — the employee list and the asset register. A check that only looked
    // for a PagedQuery argument would miss both, and the employee list is the largest
    // table in the product.
    [SkippableTheory]
    [InlineData("/api/v1/employees?pageSize=500")]
    [InlineData("/api/v1/assets?pageSize=500")]
    public async Task ALoosePageSizeParameterIsCheckedToo(string path)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient().GetAsync(path);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(
            "pageSize", await MessageOf(response), StringComparison.OrdinalIgnoreCase);
    }

    // ── what it is not ──────────────────────────────────────────────────────

    // An endpoint that does not page is untouched. A check that fired on anything with a
    // number in it would be worse than the clamp it replaces.
    [SkippableFact]
    public async Task AnUnpagedEndpointIsUnaffected()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient().GetAsync("/api/v1/auth/me");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // Authorization still comes first, which is worth stating rather than discovering.
    // The leave register is gated above the self-service floor, so this caller is
    // refused for the reason that matters most — not told their page was too big by an
    // endpoint they may not read at all.
    [SkippableFact]
    public async Task AnEndpointTheCallerMayNotReachAnswersForbiddenNotBadRequest()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ApiFactory api = await ArrangeAsync();

        HttpResponseMessage response = await api.CreateClient()
            .GetAsync("/api/v1/leave/requests?pageSize=1000");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
