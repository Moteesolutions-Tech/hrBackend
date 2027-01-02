using System.Net.Http.Headers;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.Identity;
using Motee.Application.Auth;
using Motee.Application.Assets;
using Motee.Application.Common;
using Motee.Application.Employees;
using Motee.Application.Exports;
using Motee.Application.Files;
using Motee.Application.Notifications;
using Motee.Application.Organisation;
using Motee.Application.Tenancy;
using Motee.Infrastructure.Common;
using Motee.Infrastructure.Assets;
using Motee.Infrastructure.Employees;
using Motee.Infrastructure.Exports;
using Motee.Infrastructure.Files;
using Motee.Infrastructure.Organisation;
using Motee.Infrastructure.Auth;
using Motee.Infrastructure.Identity;
using Motee.Infrastructure.Notifications;
using Motee.Infrastructure.Notifications.Templates;
using Motee.Infrastructure.Persistence;
using Motee.Infrastructure.Tenancy;

namespace Motee.Infrastructure;

/// <summary>
/// Registers infrastructure concerns (database, external services) with the DI container,
/// so the API project never has to reference the database provider directly.
/// </summary>
public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        string connectionString = configuration.GetConnectionString("Default")
            ?? throw new InvalidOperationException(
                "Connection string 'Default' was not found. Set ConnectionStrings:Default in "
                + "appsettings.Development.json or via 'dotnet user-secrets set'.");

        services.AddScoped<Audit.AuditSaveChangesInterceptor>();
        services.AddScoped<Application.Audit.IAuditTrail, Audit.AuditTrail>();

        // The interceptor is resolved per context because it reads the current request
        // for the actor and the IP. Registering it as a singleton would attribute every
        // change to whoever happened to make the first one.
        services.AddDbContext<MoteeDbContext>((provider, options) => options
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(provider.GetRequiredService<Audit.AuditSaveChangesInterceptor>()));

        services.AddScoped<ITenantRepository, TenantRepository>();
        services.AddScoped<ITenantLogoLinker, Tenancy.TenantLogoLinker>();
        services.AddScoped<ITenantSlugGenerator, TenantSlugGenerator>();
        services.AddScoped<Authorization.AccessLevelSeeder>();
        services.AddMemoryCache();
        services.AddScoped<IUserPermissions, Authorization.UserPermissions>();
        services.AddScoped<Application.Authorization.IDataScopeResolver, Authorization.DataScopeResolver>();
        services.AddScoped<Application.Authorization.IAccessLevelService, Authorization.AccessLevelService>();

        // C3 — one person's permissions, adjusted on top of the levels they hold. The
        // merge itself lives in UserPermissions, so this service only writes the rows.
        services.AddScoped<
            Application.Authorization.IPermissionOverrideService,
            Authorization.PermissionOverrideService>();
        services.AddScoped<Application.Authorization.ITenantUserService, Authorization.TenantUserService>();
        services.AddScoped<ITenantRegistrationService, TenantRegistrationService>();
        services.AddScoped<
            Application.Tenancy.ITenantClosureService, Tenancy.TenantClosureService>();
        services.AddScoped<IOtpService, OtpService>();
        services.AddScoped<IUserLookup, UserLookup>();
        services.AddScoped<IAccessTokenService, AccessTokenService>();
        services.AddScoped<ILoginService, LoginService>();
        services.AddScoped<IRefreshTokenService, RefreshTokenService>();
        services.AddScoped<IPasswordResetService, PasswordResetService>();
        services.AddScoped<IPasswordChangeService, PasswordChangeService>();

        // Shared by both of those: one copy of the validator pass, the history trimming
        // and the stamp rotation, so a reuse policy cannot apply to one route and not
        // the other.
        services.AddScoped<Auth.PasswordWriter>();
        services.AddScoped<ISessionIssuer, SessionIssuer>();
        services.AddScoped<IDepartmentService, DepartmentService>();
        services.AddScoped<IDepartmentBudgetService, Organisation.DepartmentBudgetService>();
        services.AddScoped<IBranchService, BranchService>();
        services.AddScoped<
            Motee.Application.Branches.IBranchPerformanceService,
            Motee.Infrastructure.Branches.BranchPerformanceService>();
        services.AddScoped<
            Motee.Application.Branches.IBranchFiguresService,
            Motee.Infrastructure.Branches.BranchFiguresService>();
        services.AddScoped<
            Motee.Application.Recruitment.IRecruitmentFlowService,
            Motee.Infrastructure.Recruitment.RecruitmentFlowService>();
        services.AddScoped<IBusinessUnitService, BusinessUnitService>();
        services.AddScoped<ICostCentreService, CostCentreService>();
        services.AddScoped<Application.Onboarding.IOnboardingService, Onboarding.OnboardingService>();
        services.AddScoped<Application.Onboarding.IOnboardingDay, Onboarding.OnboardingDay>();
        services.AddScoped<
            Application.Onboarding.IOnboardingCompletion, Onboarding.OnboardingCompletion>();
        services.AddScoped<Application.Onboarding.IJoinerPackService, Onboarding.JoinerPackService>();
        services.AddScoped<Application.Offboarding.IOffboardingService, Offboarding.OffboardingService>();
        services.AddScoped<Application.Approvals.IApproverResolution, Approvals.ApproverResolution>();
        services.AddScoped<Application.Approvals.IApprovalService, Approvals.ApprovalService>();
        services.AddScoped<Application.Approvals.IApprovalTemplateService, Approvals.ApprovalTemplateService>();
        services.AddScoped<Application.Approvals.IApprovalDelegationService, Approvals.ApprovalDelegationService>();
        services.AddScoped<Approvals.ApprovalTemplateSeeder>();
        services.AddScoped<Approvals.ApprovalAttachmentLinker>();
        services.AddScoped<Approvals.ApprovalNotices>();
        services.AddScoped<Leave.LeaveSeeder>();
        services.AddScoped<Attendance.WorkScheduleSeeder>();
        services.AddScoped<Leave.LeaveYearResolver>();
        services.AddScoped<Leave.LeaveSchemeResolver>();

        // "Today, where the company is." Scoped because it remembers the zone for the
        // company it was asked about, and a request serves one company.
        services.AddScoped<Common.TenantDay>();

        // Opening and shutting somebody's way in, as one answer rather than one per
        // module. Offboarding had the only correct version and kept it private, so
        // deleting an employee closed nothing.
        services.AddScoped<Common.AccountDoor>();

        // Keeps a staff applicant's own view level with the candidate record the
        // hiring team is working.
        services.AddScoped<Recruitment.InternalApplicationMirror>();

        // Shared by the request service and the approval observer: a request is
        // submitted in one place and decided in another.
        services.AddScoped<Leave.LeaveNotices>();
        services.AddScoped<Leave.HolidayLookup>();

        // Who else is off, whether the cover is away, whether the team would be left
        // short. Shared by the quote the form asks for and the rows the review screen
        // reads, so the warning somebody sees before submitting is the one the approver
        // sees afterwards.
        services.AddScoped<Leave.LeaveWarnings>();
        services.AddScoped<Application.Leave.ILeaveBalanceService, Leave.LeaveBalanceService>();
        services.AddScoped<Application.Leave.ILeaveRequestService, Leave.LeaveRequestService>();
        services.AddScoped<Application.Leave.ILeavePolicyService, Leave.LeavePolicyService>();
        services.AddScoped<Application.Leave.ILeaveSchemeService, Leave.LeaveSchemeService>();
        // Registered as itself as well as behind its interface, and resolved to the one
        // instance either way. Approving a request for new hours needs the staging half,
        // which saves nothing so that the hours and the decision go in as one write —
        // and that is not something to put on the interface the API talks to.
        services.AddScoped<Attendance.WorkScheduleService>();
        services.AddScoped<Application.Attendance.IWorkScheduleService>(
            provider => provider.GetRequiredService<Attendance.WorkScheduleService>());
        services.AddScoped<
            Application.Attendance.IAttendanceService, Attendance.AttendanceService>();
        services.AddScoped<
            Application.Attendance.IAttendancePolicyService,
            Attendance.AttendancePolicyService>();
        services.AddScoped<
            Application.Attendance.ITimesheetService, Attendance.TimesheetService>();
        services.AddScoped<
            Application.Attendance.IAttendanceCorrectionService,
            Attendance.AttendanceCorrectionService>();
        services.AddScoped<
            Application.Performance.IPerformanceGoalService,
            Performance.PerformanceGoalService>();
        services.AddScoped<
            Application.Performance.IPerformanceReviewService,
            Performance.PerformanceReviewService>();
        services.AddScoped<
            Application.Performance.IPerformanceFeedbackService,
            Performance.PerformanceFeedbackService>();
        services.AddScoped<
            Application.Expenses.IExpenseClaimService, Expenses.ExpenseClaimService>();
        services.AddScoped<
            Application.Compensation.ICompensationService,
            Compensation.CompensationService>();
        services.AddScoped<
            Application.Organisation.IBranchMoveService,
            Organisation.BranchMoveService>();

        // The one writer that moves an employee between branches, shared by the sweep
        // and the approval observer.
        services.AddScoped<Organisation.BranchMovePosting>();
        services.AddScoped<
            Application.Documents.IDocumentService, Documents.DocumentService>();
        services.AddScoped<Documents.DocumentNotices>();
        services.AddScoped<
            Application.Contracts.IContractService, Contracts.ContractService>();
        services.AddScoped<
            Application.Notifications.INotificationService,
            Notifications.NotificationService>();
        services.AddScoped<
            Application.Announcements.IAnnouncementService,
            Announcements.AnnouncementService>();
        services.AddScoped<
            Application.Dashboard.IDashboardService, Dashboard.DashboardService>();
        services.AddScoped<
            Application.Calendar.ICalendarService, Calendar.CalendarService>();
        services.AddScoped<
            Application.Sickness.ISicknessService, Sickness.SicknessService>();
        services.AddScoped<Sickness.SicknessEntitlementReader>();

        // The scheme settings that govern a record rather than its pay — the
        // return-to-work trigger, the self-certification window and the occupational
        // health threshold. Separate from the entitlement reader because the record
        // list resolves them a page at a time.
        services.AddScoped<Sickness.SicknessRuleResolver>();

        // The company's own absence rules, and the modules that score against them. The
        // rules reader is what stops a 26-week window being saved and then ignored by
        // every calculation.
        services.AddScoped<
            Application.Sickness.ISicknessSettingsService, Sickness.SicknessSettingsService>();
        services.AddScoped<Sickness.AbsenceRules>();
        services.AddScoped<
            Application.Sickness.IAbsenceReviewService, Sickness.AbsenceReviewService>();

        // Tells whoever a leave or sickness scheme's notify list names. Shared by both
        // scheme types: four lists, one shape.
        services.AddScoped<Notifications.SchemeNotifier>();
        services.AddScoped<
            Application.Sickness.ISicknessSchemeService, Sickness.SicknessSchemeService>();
        services.AddScoped<
            Application.Sickness.ISickPayService, Sickness.SickPayService>();
        services.AddScoped<
            Application.Headcount.IHeadcountService, Headcount.HeadcountService>();
        services.AddScoped<
            Application.Headcount.IHeadcountScenarioService,
            Headcount.HeadcountScenarioService>();
        services.AddScoped<
            Application.Diversity.IDiversityService, Diversity.DiversityService>();
        services.AddScoped<
            Application.Workforce.IWorkforceRequestService,
            Workforce.WorkforceRequestService>();
        services.AddScoped<
            Application.Workforce.IWorkforceAnalyticsService,
            Workforce.WorkforceAnalyticsService>();
        services.AddScoped<
            Application.Workforce.IHireTrackerService, Workforce.HireTrackerService>();
        services.AddScoped<
            Application.Workforce.IWorkforceRiskService, Workforce.WorkforceRiskService>();
        services.AddScoped<Workforce.WorkforceRiskNotices>();
        services.AddScoped<
            Application.Organisation.IEmploymentTypeService,
            Organisation.EmploymentTypeService>();
        services.AddScoped<Organisation.EmploymentTypeSeeder>();
        services.AddScoped<Organisation.OrganisationSeeder>();
        services.AddScoped<Organisation.BudgetCategorySeeder>();
        services.AddScoped<Organisation.CostCentreSeeder>();
        services.AddScoped<Documents.DocumentFolderSeeder>();
        services.AddScoped<Sickness.SicknessSchemeSeeder>();
        services.AddScoped<
            Application.Organisation.IPositionService, Organisation.PositionService>();
        services.AddScoped<
            Application.Benefits.IBenefitPlanService, Benefits.BenefitPlanService>();
        services.AddScoped<Benefits.BenefitPlanSeeder>();
        services.AddScoped<Application.Loans.ILoanService, Loans.LoanService>();
        services.AddScoped<
            Application.Checklists.IChecklistService, Checklists.ChecklistService>();
        services.AddScoped<Checklists.ChecklistSeeder>();
        services.AddScoped<Work.TaskNotices>();
        services.AddScoped<Application.Work.ITaskService, Work.TaskService>();
        services.AddScoped<
            Application.Recognition.IKudosService, Recognition.KudosService>();
        services.AddScoped<
            Application.Suggestions.ISuggestionService, Suggestions.SuggestionService>();
        services.AddScoped<
            Application.Knowledge.IKnowledgeService, Knowledge.KnowledgeService>();
        services.AddScoped<Application.Surveys.ISurveyService, Surveys.SurveyService>();
        services.AddScoped<
            Application.Helpdesk.IHelpdeskService, Helpdesk.HelpdeskService>();
        services.AddScoped<
            Application.Community.ICommunityService, Community.CommunityService>();
        services.AddScoped<
            Application.Community.ICongratulationService, Community.CongratulationService>();
        services.AddScoped<
            Application.Learning.ILearningService, Learning.LearningService>();
        services.AddScoped<
            Application.Learning.ICertificationService, Learning.CertificationService>();
        services.AddScoped<
            Application.Relations.IErCaseService, Relations.ErCaseService>();

        // Scoped, and resolved once per request inside the service: the
        // permission check asks it once per endpoint attribute, and the answer
        // cannot change mid-response.
        services.AddScoped<
            Application.Settings.IEnabledFeatures, Settings.EnabledFeatures>();
        services.AddScoped<
            Application.Settings.ISettingsService, Settings.SettingsService>();
        services.AddScoped<
            Application.Settings.IPickListService, Settings.PickListService>();
        services.AddScoped<
            Application.Settings.INotificationPreferenceService,
            Settings.NotificationPreferenceService>();
        services.AddScoped<
            Application.Settings.ISecuritySettingsService, Settings.SecuritySettingsService>();

        services.AddScoped<Application.Health.IOhService, Health.OhService>();
        services.AddScoped<
            Application.Employees.IEmployeeNoteService, Employees.EmployeeNoteService>();
        services.AddScoped<
            Application.Attendance.IShiftService, Attendance.ShiftService>();
        services.AddScoped<
            Application.Company.ICompanyService, Company.CompanyService>();
        services.AddScoped<
            Application.Company.ICompanyVerificationService,
            Company.CompanyVerificationService>();

        // Registered concretely as well as behind its interface: the compliance
        // service needs its shared describe helper rather than the published
        // contract, and two places deriving the same compliance standing is how
        // they come to disagree.
        services.AddScoped<Eor.EorService>();
        services.AddScoped<Application.Eor.IEorService>(
            provider => provider.GetRequiredService<Eor.EorService>());
        services.AddScoped<
            Application.Eor.IEorComplianceService, Eor.EorComplianceService>();
        services.AddScoped<
            Application.Eor.IEorBillingService, Eor.EorBillingService>();
        services.AddScoped<
            Application.Workflows.IWorkflowService, Workflows.WorkflowService>();
        services.AddScoped<
            Application.Workflows.IWorkflowRunService, Workflows.WorkflowRunService>();
        services.AddScoped<
            Application.Workflows.IWorkflowTrigger, Workflows.WorkflowTrigger>();
        services.AddScoped<
            Application.Workflows.IWorkflowStarter, Workflows.WorkflowStarter>();

        // Hangfire is hosted by the API; anything else starts a delayed run as the
        // event lands, so the flow is exercised without a queue.
        services.TryAddScoped<
            Application.Workflows.IWorkflowStartQueue, Workflows.InlineWorkflowStartQueue>();
        services.AddScoped<Workflows.WorkflowSeeder>();
        services.AddScoped<Application.Projects.IProjectService, Projects.ProjectService>();
        services.AddScoped<
            Application.Projects.IProjectTimeService, Projects.ProjectTimeService>();
        services.AddScoped<
            Application.Projects.IProjectRiskService, Projects.ProjectRiskService>();
        services.AddScoped<
            Application.Projects.IProjectDocumentService, Projects.ProjectDocumentService>();
        services.AddScoped<
            Application.Projects.IProjectGoLiveService, Projects.ProjectGoLiveService>();
        services.AddScoped<
            Application.Recruitment.IVacancyService, Recruitment.VacancyService>();
        services.AddScoped<
            Application.Recruitment.ICandidateService, Recruitment.CandidateService>();
        services.AddScoped<
            Application.Recruitment.IPublicVacancyService, Recruitment.PublicVacancyService>();
        services.AddScoped<
            Application.Recruitment.IOfferSignatureService, Recruitment.OfferSignatureService>();
        services.AddScoped<
            Application.Recruitment.IPublicOfferSignatureService,
            Recruitment.PublicOfferSignatureService>();
        services.AddScoped<
            Application.Recruitment.ICandidateCommunicationService,
            Recruitment.CandidateCommunicationService>();
        services.AddScoped<
            Application.Recruitment.IVacancyScheduleRunner,
            Recruitment.VacancyScheduleRunner>();

        AddCaptcha(services, configuration);
        services.AddScoped<
            Application.Recruitment.IInterviewService, Recruitment.InterviewService>();
        services.AddScoped<
            Application.Recruitment.IRecruitmentSettingsService,
            Recruitment.RecruitmentSettingsService>();
        services.AddScoped<Application.Leave.ILeaveYearEndService, Leave.LeaveYearEndService>();
        services.AddScoped<ICurrentEmployee, Common.CurrentEmployee>();

        // Registered as the interface, not the class: the engine resolves every observer
        // and matches on subject type, so a module joins by adding a registration here
        // and nothing in the engine changes.
        services.AddScoped<Application.Approvals.IApprovalObserver, Leave.LeaveApprovalObserver>();
        services.AddScoped<
            Application.Approvals.IApprovalObserver, Sickness.SicknessApprovalObserver>();
        services.AddScoped<
            Application.Approvals.IApprovalObserver, Recruitment.VacancyApprovalObserver>();
        services.AddScoped<
            Application.Approvals.IApprovalObserver, Onboarding.OnboardingApprovalObserver>();
        services.AddScoped<
            Application.Approvals.IApprovalObserver, Compensation.SalaryApprovalObserver>();
        services.AddScoped<
            Application.Approvals.IApprovalObserver, Offboarding.OffboardingApprovalObserver>();
        services.AddScoped<
            Application.Approvals.IApprovalObserver, Organisation.BranchMoveApprovalObserver>();
        services.AddScoped<
            Application.Approvals.IApprovalObserver, Expenses.ExpenseApprovalObserver>();

        // Starting the exit workflow, which both routes to the same decision need: the
        // module's own approve button and the last step of a chain.
        services.AddScoped<Offboarding.ExitWorkflow>();
        services.AddScoped<Application.Platform.IPlatformService, Platform.PlatformService>();
        services.AddScoped<ICurrentEmployee, Common.CurrentEmployee>();
        services.AddScoped<IAssetService, AssetService>();
        services.AddScoped<AvatarLinker>();
        services.AddScoped<IEmployeeService, EmployeeService>();
        services.AddScoped<
            Application.Employees.IWorkforceDataQualityService,
            Employees.WorkforceDataQualityService>();
        services.AddScoped<IChangeRequestService, Employees.ChangeRequestService>();
        services.AddScoped<
            Application.Employees.IProbationService, Employees.ProbationService>();
        services.AddScoped<
            IEmployeeProfileRecordService, Employees.EmployeeProfileRecordService>();
        services.AddScoped<Application.Skills.ISkillService, Skills.SkillService>();
        services.AddScoped<Skills.SkillCatalogueSeeder>();
        services.AddScoped<
            Application.Recruitment.IInternalJobService, Recruitment.InternalJobService>();
        // The one copy of "which employees does this scope reach", used by every
        // register that narrows.
        services.AddScoped<Authorization.EmployeeReach>();
        services.AddScoped<Authorization.HrAdmins>();

        // The one copy of "who can act on this module right now", which is how a notice
        // addressed to a queue rather than to a person finds its recipients.
        services.AddScoped<Authorization.ModuleAudience>();

        // Telling people about tickets, cases and expense decisions. Separate from the
        // services that cause them so a notice can be raised after the save and fail on
        // its own without taking the save with it.
        services.AddScoped<Helpdesk.HelpdeskNotices>();
        services.AddScoped<Relations.CaseNotices>();
        services.AddScoped<Expenses.ExpenseNotices>();

        // The one standing condition of the three: a case past its target date, which
        // becomes true overnight with nobody present to be told.
        services.AddScoped<
            Application.Relations.ICaseOverdueSweep, Relations.CaseOverdueSweep>();

        services.AddScoped<Reports.ReportRowProviders>();
        services.AddScoped<Reports.ReportSummaryProviders>();
        services.AddScoped<Reports.ReportLookups>();
        services.AddScoped<Reports.LeaveMonthSplit>();
        services.AddScoped<Application.Reports.IReportService, Reports.ReportService>();
        services.AddScoped<
            Application.Reports.IReportDeliveryRunner, Reports.ReportDeliveryRunner>();
        services.AddScoped<
            Application.Branches.IBranchReportRunner, Branches.BranchReportRunner>();
        services.AddScoped<Application.Search.ISearchService, Search.SearchService>();
        services.AddScoped<IEmployeeImportService, EmployeeImportService>();
        services.AddScoped<IEmployeeInvitationService, EmployeeInvitationService>();
        services.AddScoped<IExportService, ExportService>();
        services.AddScoped<IExportRunner, ExportRunner>();
        services.AddScoped<IFileUploadService, FileUploadService>();
        services.AddSingleton<AppLinks>();

        AddFileStorage(services, configuration);
        AddAlerting(services, configuration);

        // Hangfire is hosted by the API; anything else runs the export inline.
        services.TryAddScoped<IExportQueue, InlineExportQueue>();
        services.AddScoped<ITenantSetupService, TenantSetupService>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IDebugMode, DebugMode>();

        AddEmailProvider(services, configuration);
        AddEmailTemplates(services);

        // Hangfire is hosted by the API; anything else (tests, tooling) sends inline.
        services.TryAddScoped<IEmailQueue, InlineEmailQueue>();

        services
            .AddIdentityCore<ApplicationUser>(options =>
            {
                // The sign-up form promises "Min. 8 chars" and nothing else;
                // Identity's defaults would reject passwords the form accepted.
                options.Password.RequiredLength = RegisterTenantValidator.MinimumPasswordLength;
                options.Password.RequireDigit = false;
                options.Password.RequireLowercase = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireNonAlphanumeric = false;

                // One address belongs to one company; Identity's global check is
                // exactly right, backed by the unique index on users.
                options.User.RequireUniqueEmail = true;

                options.SignIn.RequireConfirmedEmail = true;

                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            })
            .AddEntityFrameworkStores<MoteeDbContext>()
            // Generates the 6-digit codes the verify-otp and password-reset screens
            // expect. AddDefaultTokenProviders lives in the ASP.NET Core framework
            // assembly, which this class library does not reference.
            .AddTokenProvider<EmailTokenProvider<ApplicationUser>>(TokenOptions.DefaultEmailProvider);

        // Must come after AddIdentityCore, which registers the username-based default.
        services.RemoveAll<IUserValidator<ApplicationUser>>();
        services.AddScoped<IUserValidator<ApplicationUser>, EmailOnlyUserValidator>();

        // Added alongside Identity's own rather than replacing it. The options
        // above are the floor every tenant shares; this applies whatever the
        // company asked for on top, and both have to pass — so the stricter of
        // the two wins without either having to know about the other.
        //
        // A validator rather than a check at each call site, because a password
        // is set in three places — registration, accepting an invitation, and a
        // reset — and all three already run every registered validator. One of
        // them forgetting is how a policy ends up applying to two paths
        // out of three.
        services.AddScoped<
            IPasswordValidator<ApplicationUser>, Settings.TenantPasswordValidator>();


        return services;
    }

    // S3 only. Local disk was tempting for development, but two ECS tasks would each
    // write to their own volume and half the downloads would 404 — a bug that only
    // appears once it is deployed. Tests register their own in-memory storage.
    //
    // With no bucket configured the AWS client is not registered at all. Building one
    // resolves credentials there and then, and storage is now a dependency of the
    // employee and invitation services — so a missing key took down every employee and
    // join request, not merely the uploads.
    // Slack when a webhook is configured, nothing otherwise.
    //
    // The careers link's captcha, off until somebody configures a secret.
    //
    // Same shape as alerting below, and for the same reason: off is a registration rather
    // than a flag each caller tests. A missing secret means the challenge passes, so the
    // page works with no keys and starts enforcing the moment they are set — no deploy,
    // no code change, and nothing to remember to turn on.
    private static void AddCaptcha(IServiceCollection services, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration["Captcha:Turnstile:SecretKey"]))
        {
            services.AddSingleton<Application.Common.ICaptchaVerifier, Common.NoCaptcha>();
            return;
        }

        // Short timeout. An applicant is waiting on this, and Cloudflare being slow must
        // not hold the request open — the verifier treats an outage as a pass.
        services.AddHttpClient(Common.TurnstileVerifier.HttpClientName, client =>
            client.Timeout = TimeSpan.FromSeconds(5));

        services.AddSingleton<Application.Common.ICaptchaVerifier, Common.TurnstileVerifier>();
    }

    // Decided here rather than inside the sink so the no-op is a real registration: a
    // caller asking "is alerting on" each time is a caller that can forget to.
    private static void AddAlerting(IServiceCollection services, IConfiguration configuration)
    {
        string? webhook = configuration["Alerts:Slack:WebhookUrl"];

        if (string.IsNullOrWhiteSpace(webhook))
        {
            services.AddSingleton<Application.Alerts.IAlertSink, Alerts.NoopAlertSink>();
            return;
        }

        // Named and pooled, with a short timeout. An alert is best-effort: a Slack outage
        // must not hold a request thread open, and the caller is usually an exception
        // handler that is already late.
        services.AddHttpClient(Alerts.SlackAlertSink.HttpClientName, client =>
            client.Timeout = TimeSpan.FromSeconds(5));

        // Singleton so the throttle's memory survives between requests — a per-request
        // throttle would never suppress anything.
        services.AddSingleton<Alerts.AlertThrottle>();

        // The Slack sink is no longer what callers get. It sits behind a queue, so
        // raising an alert does not make a request wait on an HTTP POST — see
        // QueuedAlertSink for why this queue is in memory rather than Hangfire.
        services.AddSingleton<Alerts.SlackAlertSink>();

        // Bounded, and dropping the oldest when full. A queue that grows without
        // limit turns a burst of failures into a memory problem on top of whatever
        // was already wrong, and the newest alert is the one worth keeping.
        services.AddSingleton(
            Channel.CreateBounded<Application.Alerts.Alert>(
                new BoundedChannelOptions(200)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                }));

        services.AddSingleton<Application.Alerts.IAlertSink, Alerts.QueuedAlertSink>();
        services.AddHostedService<Alerts.AlertDispatcher>();
    }

    private static void AddFileStorage(IServiceCollection services, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration["Storage:Bucket"]))
        {
            services.TryAddScoped<IFileStorage, UnconfiguredFileStorage>();
            return;
        }

        string? serviceUrl = configuration["Storage:ServiceUrl"];

        if (string.IsNullOrWhiteSpace(serviceUrl))
        {
            // S3 itself. Credentials come from the environment — on ECS that is the
            // task role, so there are no keys to store anywhere.
            services.AddAWSService<Amazon.S3.IAmazonS3>();
        }
        else
        {
            AddCompatibleStorage(services, configuration, serviceUrl);
        }

        services.TryAddScoped<IFileStorage, S3FileStorage>();
    }

    // Cloudflare R2, Backblaze B2, MinIO — anything that speaks the S3 API at its own
    // address. Two settings make the difference: the endpoint, and path-style
    // addressing, because bucket-as-subdomain only resolves against Amazon's domains.
    private static void AddCompatibleStorage(
        IServiceCollection services,
        IConfiguration configuration,
        string serviceUrl)
    {
        string accessKey = configuration["Storage:AccessKey"]
            ?? throw new InvalidOperationException(
                "Storage:ServiceUrl is set, so Storage:AccessKey is required. The AWS "
                + "credential chain does not apply to a non-Amazon endpoint.");

        string secretKey = configuration["Storage:SecretKey"]
            ?? throw new InvalidOperationException(
                "Storage:ServiceUrl is set, so Storage:SecretKey is required.");

        // Signing still needs a region even where the store has no regions of its
        // own. R2 expects "auto".
        string region = configuration["Storage:Region"] ?? "auto";

        // Singleton: the client is thread-safe, holds its connection pool, and is
        // built for reuse. It is also why an unreachable endpoint surfaces on first
        // use rather than at startup.
        services.AddSingleton<Amazon.S3.IAmazonS3>(_ => new Amazon.S3.AmazonS3Client(
            new Amazon.Runtime.BasicAWSCredentials(accessKey, secretKey),
            new Amazon.S3.AmazonS3Config
            {
                ServiceURL = serviceUrl,
                ForcePathStyle = true,
                AuthenticationRegion = region,
            }));
    }

    // The list of every email the system can send. Adding one is a model record, a
    // template class, and a line here - no business service changes, and nothing else
    // in the codebase has to know the wording exists.
    private static void AddEmailTemplates(IServiceCollection services)
    {
        services.AddScoped<IEmailDispatcher, EmailDispatcher>();
        services.AddScoped<IEmailDeliveryLog, Notifications.EmailDeliveryLog>();

        services.AddScoped<IEmailTemplate<OtpCodeEmail>, OtpCodeEmailTemplate>();
        services.AddScoped<
            IEmailTemplate<AccountAlreadyExistsEmail>, AccountAlreadyExistsEmailTemplate>();
        services.AddScoped<IEmailTemplate<ExportReadyEmail>, ExportReadyEmailTemplate>();
        services.AddScoped<
            IEmailTemplate<AccountClosureRequestedEmail>,
            AccountClosureRequestedEmailTemplate>();
        services.AddScoped<
            IEmailTemplate<AccountClosureScheduledEmail>,
            AccountClosureScheduledEmailTemplate>();
        services.AddScoped<
            IEmailTemplate<ScheduledReportReadyEmail>, ScheduledReportReadyEmailTemplate>();
        services.AddScoped<IEmailTemplate<EmployeeInviteEmail>, EmployeeInviteEmailTemplate>();
    }

    private static void AddEmailProvider(IServiceCollection services, IConfiguration configuration)
    {
        string provider = configuration["Email:Provider"]?.Trim().ToLowerInvariant() ?? "none";

        switch (provider)
        {
            case "resend":
                services.AddHttpClient<IEmailSender, ResendEmailSender>(client =>
                {
                    client.BaseAddress = new Uri("https://api.resend.com/");
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                        "Bearer",
                        configuration["Resend:ApiKey"]
                            ?? throw new InvalidOperationException(
                                "Email:Provider is 'resend' but Resend:ApiKey is not configured."));
                });
                break;

            default:
                // TryAdd so a caller that registered its own sender first — tests,
                // tooling — keeps it rather than being silently replaced.
                services.TryAddScoped<IEmailSender, NoopEmailSender>();
                break;
        }
    }
}
