using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application;
using Motee.Application.Auth;
using Motee.Application.Tenancy;
using Motee.Infrastructure;
using Motee.Infrastructure.Persistence;

namespace Motee.Tests.Integration;

// Connects to a database you have already created and never applies schema.
// Opt-in: without MOTEE_TEST_CONNECTION set, integration tests skip rather than
// fail, so the suite still runs on a machine with no database.
public sealed class PostgresFixture : IAsyncLifetime
{
    public const string ConnectionVariable = "MOTEE_TEST_CONNECTION";

    public string? SkipReason { get; private set; }

    public string? ConnectionString { get; private set; }

    public async Task InitializeAsync()
    {
        ConnectionString = Environment.GetEnvironmentVariable(ConnectionVariable);

        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            SkipReason =
                $"Set {ConnectionVariable} to a Postgres connection string to run integration tests. "
                + "Point it at a scratch database — these tests delete rows.";
            return;
        }

        await using MoteeDbContext context = CreateContext();

        try
        {
            if (!await context.Database.CanConnectAsync())
            {
                SkipReason = $"{ConnectionVariable} is set but the database is unreachable.";
                return;
            }
        }
        catch (Exception exception)
        {
            // Only a connection failure is a skip: the opt-in is set but the
            // server is not there.
            SkipReason = $"{ConnectionVariable} is set but unreachable: {exception.Message}";
            return;
        }

        // Everything past here throws rather than skipping. An unapplied schema or
        // a model that will not map are real breaks, and a catch-all here used to
        // turn both into "every integration test skipped" — which reads as green
        // in CI. One mis-mapped property silently took the whole suite out of the
        // run once; it should have been a hard failure on the first line.
        await context.Tenants.AnyAsync();
    }

    // Tenant-scoped entities are filtered by the context, so a verification query
    // has to say which tenant it is asking as. Passing null sees no scoped rows at
    // all, which is what an unauthenticated context should see.
    public MoteeDbContext CreateContext(Guid? tenantId = null)
    {
        DbContextOptions<MoteeDbContext> options = new DbContextOptionsBuilder<MoteeDbContext>()
            .UseNpgsql(ConnectionString)
            .UseSnakeCaseNamingConvention()
            .Options;

        return new MoteeDbContext(options, new FixedTenant(tenantId));
    }

    internal sealed class FixedTenant(Guid? tenantId) : ICurrentTenant
    {
        public Guid? TenantId { get; } = tenantId;
    }

    // Settable so a test can act as one tenant, then another, against the same
    // service provider.
    public sealed class MutableTenant : ICurrentTenant
    {
        private Guid? _tenantId;

        // Mirrors the API's CurrentTenant: an explicit tenant wins, and with none set
        // it falls back to whatever a background job or a joiner made ambient. Without
        // this the double is more capable than production and hides the case where
        // AmbientTenant is the only thing resolving a tenant at all.
        public Guid? TenantId
        {
            get => _tenantId ?? AmbientTenant.TenantId;
            set => _tenantId = value;
        }
    }

    // Exercises the real DI graph — UserManager, password hasher, slug generator
    // and the transaction — rather than a hand-assembled service.
    public ServiceProvider BuildProvider(Action<IServiceCollection>? configure = null)
    {
        ServiceCollection services = new();

        services.AddLogging();

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = ConnectionString,
                ["JwtSettings:SigningKey"] = "test-signing-key-long-enough-for-hmac-sha256-abcdef",
                ["JwtSettings:AccessTokenMinutes"] = "15",
                ["App:BaseUrl"] = "https://app.test",
            })
            .Build();

        services.AddSingleton(configuration);

        // DebugMode needs an environment. Named Development but with App:Debug unset,
        // so the fixed-code path stays off and tests exercise real Identity token
        // generation and verification.
        services.AddSingleton<IHostEnvironment>(new TestHostEnvironment());

        // S3 is the only storage in production code, so tests supply their own
        // rather than reaching for AWS credentials.
        services.AddSingleton<InMemoryFileStorage>();
        services.AddSingleton<Motee.Application.Exports.IFileStorage>(
            provider => provider.GetRequiredService<InMemoryFileStorage>());

        // Request-scoped in the API; tests stand in for it so services that record
        // who asked can be exercised without an HTTP context.
        services.AddSingleton<StubRequestContext>();
        services.AddSingleton<Motee.Application.Common.IRequestContext>(
            provider => provider.GetRequiredService<StubRequestContext>());

        services.AddSingleton<MutableTenant>();
        services.AddSingleton<ICurrentTenant>(provider => provider.GetRequiredService<MutableTenant>());

        // Applied before AddInfrastructure so TryAdd registrations defer to it.
        configure?.Invoke(services);

        services.AddApplication();
        services.AddInfrastructure(configuration);

        return services.BuildServiceProvider();
    }

    public sealed class StubRequestContext : Motee.Application.Common.IRequestContext
    {
        public string? RequestId => "test-request";

        public string? CorrelationId => "test-correlation";

        // Populated by default: production always has a signed-in user behind
        // [Authorize], and services that check ownership fail closed without one.
        public string? UserId { get; set; } = Guid.NewGuid().ToString();

        public string? UserEmail { get; set; } = "tester@acme.com";

        // Settable, so a test can be the device reading the security screen. Null by
        // default: most tests never sign in, and a session id that named nothing would
        // be worse than admitting there is no session.
        public string? SessionId { get; set; }

        public string? IpAddress => null;

        public string? UserAgent => "Motee.Tests";

        // Settable so a test can assert the audit trail records where a change came
        // from. Null by default, matching background work, which has no request.
        public string? Endpoint { get; set; }

        public string? HttpMethod { get; set; }

        // Settable so a test can assert the audit trail records a duration. Null by
        // default, matching background work, which is not a request and has no length.
        public TimeSpan? Elapsed { get; set; }
    }

    public sealed class InMemoryFileStorage : Motee.Application.Exports.IFileStorage
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);

        private readonly Dictionary<string, string> _contentTypes = new(StringComparer.Ordinal);

        public IReadOnlyCollection<string> Keys => _files.Keys;

        // Recorded rather than discarded: a .xlsx served as text/csv downloads as a file
        // the browser mislabels and Excel refuses, and nothing else would notice.
        public IReadOnlyDictionary<string, string> ContentTypes => _contentTypes;

        public async Task SaveAsync(
            string key, Stream content, string contentType, CancellationToken cancellationToken = default)
        {
            using MemoryStream buffer = new();
            await content.CopyToAsync(buffer, cancellationToken);
            _files[key] = buffer.ToArray();
            _contentTypes[key] = contentType;
        }

        public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(
                _files.TryGetValue(key, out byte[]? bytes) ? new MemoryStream(bytes) : null);

        // Shaped like a presigned URL so tests can assert on expiry and file name
        // without reaching S3.
        public Task<string> GetDownloadUrlAsync(
            string key,
            TimeSpan validFor,
            string? downloadFileName = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(
                $"https://storage.test/{key}?expires={(int)validFor.TotalSeconds}"
                + $"&filename={downloadFileName}");

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            _files.Remove(key);
            _contentTypes.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;

        public string ApplicationName { get; set; } = "Motee.Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } =
            new NullFileProvider();
    }

    public async Task<RegisterTenantResult> RegisterAsync(RegisterTenantRequest request)
    {
        await using ServiceProvider provider = BuildProvider();
        using IServiceScope scope = provider.CreateScope();

        return await scope.ServiceProvider
            .GetRequiredService<ITenantRegistrationService>()
            .RegisterAsync(request);
    }

    public async Task ResetAsync()
    {
        await using MoteeDbContext context = CreateContext();

        await context.Database.ExecuteSqlRawAsync(

            "TRUNCATE approval_delegations, approval_attachments, approval_events, approval_step_instances, approval_instances, approval_template_steps, approval_templates, offboarding_handover_steps, offboarding_handovers, offboarding_clearance_items, offboarding_records, joiner_documents,guarantors, starter_tax_records, onboarding_records, "
            + "internal_applications, "
            + "interviews, offer_signatures, candidate_offers, candidate_communications, "
            + "candidate_scorecards, candidates, vacancies, "
            + "announcement_views, announcement_acknowledgements, announcements, "
            + "calendar_event_attendees, calendar_events, "
            + "sickness_scheme_enrolments, sickness_schemes, sickness_records, "
            + "statutory_sick_pay_rates, "
            + "absence_review_cases, sickness_settings, headcount_plans, headcount_scenarios, "
            + "budget_categories, cost_centres, "
            + "diversity_declarations, workforce_requests, employment_type_configs, positions, "
            + "benefit_enrolments, benefit_plans, benefit_coverage_levels, "
            + "loan_repayments, employee_loans, "
            + "checklist_completions, checklist_items, task_items, "
            + "kudos_reactions, kudos_comments, kudos_posts, "
            + "suggestion_votes, suggestion_comments, suggestions, "
            + "article_reads, article_feedback, article_bookmarks, knowledge_articles, "
            + "survey_answers, survey_responses, survey_questions, surveys, "
            + "ticket_messages, helpdesk_tickets, helpdesk_faqs, "
            + "post_poll_votes, post_poll_options, post_reactions, post_comments, "
            + "community_posts, congratulations, "
            + "go_live_completions, project_documents, project_risks, project_time_entries, "
            + "project_allocations, project_milestones, project_tasks, projects, "
            + "run_tasks, workflow_runs, workflow_tasks, workflows, "
            + "case_evidence, case_meetings, case_notes, er_cases, "
            + "certifications, quiz_attempts, course_enrollments, course_questions, "
            + "courses, "
            + "pick_list_options, notification_preferences, password_history, "
            + "eor_invoices, eor_compliance_items, eor_engagements, eor_providers, "
            + "company_verifications, oh_adjustments, oh_referrals, "
            + "employee_notes, shift_assignments, "
            + "notifications, expense_claims, contract_notes, contract_signatures, contracts, "
            + "document_acknowledgements, document_shares, document_versions, "
            + "hr_documents, document_folders, "
            + "performance_feedback, feedback_requests, performance_reviews, performance_goals, "
            + "presence_prompts, presence_check_settings, attendance_deduction_policies, "
            + "attendance_corrections, timesheets, attendance_records, work_schedules, "
            + "leave_requests, leave_adjustments, leave_carry_overs, leave_blackouts, "
            + "leave_scheme_enrolments, leave_schemes, "
            + "leave_policies, leave_types, public_holidays, audit_entries, "
            + "permission_overrides, user_access_levels, access_levels, "
            + "branch_report_deliveries, branch_report_recipients, branch_report_schedules, "
            + "branch_performance_settings, branch_moves, branches, business_units, "
            + "asset_assignments, assets, stored_files, export_jobs, employee_invitations, "
            + "probation_extensions, "
            + "workforce_risk_tasks, workforce_risk_plans, workforce_risk_events, "
            + "workforce_risk_records, workforce_risk_settings, "
            + "subscription_invoices, "
            + "report_delivery_recipients, report_deliveries, saved_reports, "
            + "employee_skills, position_skills, skills, "
            + "employee_qualifications, employee_background_checks, employee_preferences, "
            + "employee_languages, employee_career_aspirations, "
            + "employee_bank_details, employee_identity_documents, employee_medical, "
            + "employees, departments, tenant_memberships, users, tenants RESTART IDENTITY CASCADE;");
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "postgres";
}
