using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Motee.Application.Auth;

namespace Motee.Tests.Api;

// Hosts the real pipeline — routing, the permission handler, the controllers — so
// tests can reach the layer where every authorization bug in this project has
// actually been.
//
// The service tests below this were all passing while /auth/me returned an empty
// permission matrix to every user and the medical gate refused the account owner.
// Both were controller code calling a resolver that had moved.
public sealed class ApiFactory(string connectionString) : WebApplicationFactory<Program>
{
    // Set per test, before the request. The handler reads it, so a test can act as a
    // particular user without minting a real JWT — the token path is covered by the
    // session tests, and what these exercise is what happens after it.
    public Guid? ActingAs { get; set; }

    // Needed by anything the tenant query filter touches. Its absence presents as a 404
    // rather than as a missing claim.
    //
    // Left unset, it is resolved from the acting account's membership rather than left
    // out — because a real token always carries the company. TokenClaimsBuilder writes
    // it unconditionally, so a request without one is not a state the product can be in,
    // and tests that omitted it were exercising a caller that cannot exist. They passed
    // only while permissions were resolved per account instead of per company; once that
    // changed, they all answered 403.
    //
    // Set it explicitly to test a particular company, or to test the absence on purpose.
    public Guid? ActingTenant { get; set; }

    // The employee behind the account, which TokenClaimsBuilder puts on a real token
    // whenever there is one.
    //
    // Needed by anything that narrows to the caller's own record: Self scope reaches
    // nobody without it, so a self-service read comes back empty or 404s. Left null
    // for the account owner, who has no employee record — which is the distinction
    // several of these tests exist to cover.
    public Guid? ActingEmployee { get; set; }

    // Stands in for S3 where a test needs a link minted rather than refused. Left null,
    // the host keeps its unset bucket and UnconfiguredFileStorage.
    public Integration.PostgresFixture.InMemoryFileStorage? Storage { get; set; }

    // The acting account's company, when the test did not name one.
    //
    // Read straight through Npgsql rather than through a DbContext: this runs while the
    // authentication handler is building a principal, before any scope exists to resolve
    // one from. Null where there is a choice, so a test about a multi-company account has
    // to say which one it means — guessing there would hide exactly the bug worth finding.
    internal Guid? SoleCompanyOf(Guid userId)
    {
        using Npgsql.NpgsqlConnection connection = new(connectionString);
        connection.Open();

        using Npgsql.NpgsqlCommand command = new(
            "SELECT tenant_id FROM tenant_memberships WHERE user_id = @u LIMIT 2",
            connection);

        command.Parameters.AddWithValue("u", userId);

        List<Guid> companies = [];

        using Npgsql.NpgsqlDataReader reader = command.ExecuteReader();

        while (reader.Read())
        {
            companies.Add(reader.GetGuid(0));
        }

        return companies.Count == 1 ? companies[0] : null;
    }

    // Anything logged at Error, so an opaque 500 can say what actually threw.
    public List<string> Failures { get; } = [];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environments.Development);

        // UseSetting, not ConfigureAppConfiguration. The factory roots the host at the
        // API project, so its appsettings.json loads — and that file points at the
        // developer's own motee_dev. An in-memory source added afterwards did not
        // reliably win, and the tests silently ran against real data until a missing
        // column gave it away. Host configuration takes precedence, so this cannot.
        builder.UseSetting("ConnectionStrings:Default", connectionString);
        builder.UseSetting(
            "JwtSettings:SigningKey", "test-signing-key-long-enough-for-hmac-sha256-abcdef");
        builder.UseSetting("App:BaseUrl", "https://app.test");
        builder.UseSetting("Cors:Origins:0", "https://tests.local");

        // Nothing here should reach S3, and an unset bucket keeps the AWS client from
        // being constructed at all.
        builder.UseSetting("Storage:Bucket", string.Empty);

        // The host is Development so the pipeline behaves normally, but the API's own
        // appsettings.json turns App:Debug on - which would leave every test running
        // with the developer shortcuts enabled and hide exactly the exposures these
        // are here to catch. Off, matching what PostgresFixture does for the same
        // reason.
        builder.UseSetting("App:Debug", "false");

        // The envelope deliberately hides exception detail from callers, which is right
        // in production and useless in a test. Kept here so a 500 can be explained.
        builder.ConfigureLogging(logging => logging
            .ClearProviders()
            .AddProvider(new CapturingLoggerProvider(Failures)));

        builder.ConfigureTestServices(services =>
        {
            // Replaces the JWT scheme with one that trusts ActingAs. Authentication is
            // not what is under test here; authorization is.
            services.AddAuthentication(TestScheme.Name)
                .AddScheme<AuthenticationSchemeOptions, TestScheme>(TestScheme.Name, _ => { });

            services.AddSingleton(this);

            // Opt-in, because an unset bucket is the right default for almost everything
            // here. A test that reads a field built from a stored file — a logo link, an
            // avatar — needs storage that answers instead of refusing, and the refusal is
            // not what it is about.
            if (Storage is not null)
            {
                services.AddSingleton(Storage);
                services.AddSingleton<Motee.Application.Exports.IFileStorage>(Storage);
            }
        });
    }

    private sealed class CapturingLoggerProvider(List<string> failures) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Capturing(failures);

        public void Dispose()
        {
        }

        private sealed class Capturing(List<string> failures) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel < LogLevel.Error)
                {
                    return;
                }

                lock (failures)
                {
                    failures.Add($"{formatter(state, exception)} {exception}");
                }
            }
        }
    }

    internal sealed class TestScheme(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        ApiFactory factory) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Name = "Test";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (factory.ActingAs is not Guid userId)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            // Deliberately no role claim: the point of these tests is that nothing
            // downstream still derives permissions from one.
            List<Claim> claims = [new Claim(MoteeClaimTypes.Subject, userId.ToString())];

            Guid? company = factory.ActingTenant ?? factory.SoleCompanyOf(userId);

            if (company is Guid tenantId)
            {
                claims.Add(new Claim(MoteeClaimTypes.TenantId, tenantId.ToString()));
            }

            if (factory.ActingEmployee is Guid employeeId)
            {
                claims.Add(new Claim(MoteeClaimTypes.EmployeeId, employeeId.ToString()));
            }

            ClaimsPrincipal principal = new(new ClaimsIdentity(claims, Name));

            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(principal, Name)));
        }
    }
}
