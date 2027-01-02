using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Expenses;
using Motee.Application.Files;
using Motee.Application.Leave;
using Motee.Application.Organisation;
using Motee.Domain.Approvals;
using Motee.Domain.Employees;
using Motee.Domain.Expenses;
using Motee.Domain.Files;
using Motee.Domain.Leave;
using Motee.Domain.Organisation;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// "The submitter must sign" on a chain a module starts.
//
// The rule was built for POST /approvals, where the form has a signature pad and the
// request carries a signatureFileId. Every other chain is started by a module from its
// own record - leave from the booking, an expense claim from the claim - and those
// requests had nowhere at all to put one. So turning the setting on refused every leave
// request and every claim in the company outright, with a message telling the person to
// sign something their form could not collect.
//
// Reported from the hosted API: the setting was switched back off as a workaround.
//
// Written before the plumbing.
[Collection(PostgresCollection.Name)]
public class ModuleSignatureTests(PostgresFixture fixture)
{
    private static readonly DateOnly Pinned = new(2026, 3, 2);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _departmentId;
    private Guid _managerId;
    private Guid _filerId;
    private Guid _filerUserId;
    private Guid _annualTypeId;

    // ── leave: the shape where the chain starts from a request with a body ──

    [SkippableFact]
    public async Task AChainThatAsksTheSubmitterToSignRefusesUnsignedLeave()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.LeaveRequest);

        LeaveRequestResult booked = await BookAsync(provider);

        Assert.False(booked.Succeeded);

        // The engine's own sentence, carried through rather than replaced by leave's
        // generic "no workflow" line. A person told to sign can sign; a person told
        // their company has no leave policy goes and asks HR about the wrong thing.
        Assert.Contains("signed", booked.Reason!, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task AndLetsItThroughWhenTheBookingCarriesOne()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.LeaveRequest);

        Guid signature = await SignatureAsync(provider);

        LeaveRequestResult booked = await BookAsync(provider, signature);

        Assert.True(booked.Succeeded, $"{booked.Outcome} / {booked.Reason}");

        ApprovalDto approval = booked.Request!.Approval!;

        Assert.True(approval.RequiresSubmitterSignature);
        Assert.Equal(signature, approval.SubmitterSignatureFileId);

        // And it is fetchable, because an approver being told a request was signed
        // without being able to look at the signature is not evidence of anything.
        Assert.NotNull(approval.SubmitterSignatureUrl);
    }

    // The chain decides, not the module. A company that has not turned the requirement
    // on sends exactly what it sent before and nothing asks it for a signature.
    [SkippableFact]
    public async Task AChainThatDoesNotAskTakesUnsignedLeaveAsItAlwaysDid()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.LeaveRequest, signs: false);

        LeaveRequestResult booked = await BookAsync(provider);

        Assert.True(booked.Succeeded, $"{booked.Outcome} / {booked.Reason}");
        Assert.False(booked.Request!.Approval!.RequiresSubmitterSignature);
        Assert.Null(booked.Request.Approval.SubmitterSignatureFileId);
    }

    // A signature sent to a chain that did not ask is kept rather than refused. Somebody
    // signing a request they did not have to sign has said something true about
    // themselves, unlike a stray attachment appearing as evidence nobody asked for.
    [SkippableFact]
    public async Task ASignatureNobodyAskedForIsStillKept()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.LeaveRequest, signs: false);

        Guid signature = await SignatureAsync(provider);

        LeaveRequestResult booked = await BookAsync(provider, signature);

        Assert.True(booked.Succeeded, $"{booked.Outcome} / {booked.Reason}");
        Assert.Equal(signature, booked.Request!.Approval!.SubmitterSignatureFileId);
    }

    // A receipt is not a signature. The files module records what each upload was for,
    // and that is what makes this checkable rather than a matter of trusting the id.
    [SkippableFact]
    public async Task AFileThatIsNotASignatureIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.LeaveRequest);

        LeaveRequestResult booked = await BookAsync(
            provider, await AttachmentAsync(provider));

        Assert.False(booked.Succeeded);
    }

    // ── expenses: the shape where submitting takes only an id ───────────────
    //
    // Three modules hand a record they already hold to the engine and took nothing but
    // its id - a claim, a workforce request and a vacancy. They had nowhere to carry a
    // signature even in principle, which is why the submit routes now accept a body.

    [SkippableFact]
    public async Task AClaimCanBeSignedOnItsSubmitRoute()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.ExpenseClaim);

        IExpenseClaimService claims = Resolve<IExpenseClaimService>(provider);

        Guid id = (await claims.CreateAsync(Claim())).Claim!.Id;

        // Unsigned first, which is what the company was getting for every claim.
        ExpenseResult refused = await claims.SubmitAsync(id);

        Assert.False(refused.Succeeded);
        Assert.Equal(ExpenseOutcome.NoApprovalChain, refused.Outcome);
        Assert.Contains("signed", refused.Reason!, StringComparison.OrdinalIgnoreCase);

        Guid signature = await SignatureAsync(provider);

        ExpenseResult submitted = await claims.SubmitAsync(id, signature);

        Assert.True(submitted.Succeeded, $"{submitted.Outcome} / {submitted.Reason}");
        Assert.Equal(ExpenseStatus.Submitted, submitted.Claim!.Status);
        Assert.Equal(signature, submitted.Claim.Review!.SubmitterSignatureFileId);
    }

    // ── arrangement ─────────────────────────────────────────────────────────

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "GB",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        _departmentId = (await Resolve<IDepartmentService>(provider)
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _managerId = await HireAsync(provider, "Cara", "cara@acme.com");
        _filerId = await HireAsync(provider, "Bola", "bola@acme.com", _managerId);

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            _annualTypeId = await seed.LeaveTypes
                .Where(type => type.Code == "annual")
                .Select(type => type.Id)
                .FirstAsync();

            // A round allowance that does not accrue, so the booking below is affordable
            // whatever month the suite runs in.
            LeavePolicy annual = await seed.LeavePolicies
                .FirstAsync(policy => policy.LeaveTypeId == _annualTypeId);

            annual.DaysPerYear = 25m;
            annual.AccruesMonthly = false;

            // The seeded UK calendar is real, so whether a test date lands on a bank
            // holiday depends on when the suite runs.
            seed.PublicHolidays.RemoveRange(seed.PublicHolidays);

            await seed.SaveChangesAsync();
        }

        _filerUserId = await AccountAsync(provider, _filerId, "Bola");

        provider.GetRequiredService<PostgresFixture.StubRequestContext>().UserId =
            _filerUserId.ToString();

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private async Task<Guid> HireAsync(
        ServiceProvider provider,
        string first,
        string email,
        Guid? managerId = null) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Okafor",
            Email = email,
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = _departmentId,
            ManagerId = managerId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2020, 1, 1),
        })).Employee!.Id;

    // An account tied to the employee, because ICurrentEmployee reads the membership and
    // "my claims" and "my leave" both resolve the filer from the session.
    private async Task<Guid> AccountAsync(
        ServiceProvider provider,
        Guid employeeId,
        string first)
    {
        Guid userId = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.Users.Add(new Infrastructure.Identity.ApplicationUser
        {
            Id = userId,
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}-{userId:N}@acme.com",
            NormalizedEmail = $"{first.ToUpperInvariant()}-{userId:N}@ACME.COM",
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        seed.TenantMemberships.Add(new Domain.Tenants.TenantMembership
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TenantId = _tenantId,
            EmployeeId = employeeId,
            Status = Domain.Tenants.MembershipStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return userId;
    }

    // One line-manager step, which the filer has, and the signature rule under test.
    //
    // Written over whatever the seeder left rather than added beside it: a second default
    // for the same document type is not a state the engine allows, and editing the seeded
    // chain is what a real company does with it anyway.
    private static async Task SigningChainAsync(
        ServiceProvider provider,
        string documentType,
        bool signs = true)
    {
        IApprovalTemplateService templates = Resolve<IApprovalTemplateService>(provider);

        ApprovalTemplateRequest request = new()
        {
            DocumentType = documentType,
            Name = "Sign-off",
            IsDefault = true,
            Signatures = new SignatureRules { SubmitterSigns = signs },
            Steps =
            [
                new ApprovalTemplateStepRequest
                {
                    Label = "Line manager",
                    Approver = ApproverResolver.LineManager,
                    Required = true,
                },
            ],
        };

        IReadOnlyList<ApprovalTemplateDto> seeded = await templates.ListAsync(documentType);

        ApprovalTemplateResult written = seeded.Count > 0
            ? await templates.UpdateAsync(seeded[0].Id, request)
            : await templates.CreateAsync(request);

        Assert.True(written.Succeeded, written.Outcome.ToString());
    }

    // Far enough out to clear the 14-day notice the seeded annual policy asks for, and
    // landing on a Monday so the range is five working days whatever the pinned date is.
    private Task<LeaveRequestResult> BookAsync(
        ServiceProvider provider,
        Guid? signatureFileId = null)
    {
        DateOnly monday = NextMonday(Pinned.AddDays(30));

        return Resolve<ILeaveRequestService>(provider).SubmitAsync(new LeaveRequestSubmission
        {
            EmployeeId = _filerId,
            LeaveTypeId = _annualTypeId,
            StartDate = monday,
            EndDate = monday.AddDays(4),
            Reason = "Holiday",
            SignatureFileId = signatureFileId,
        });
    }

    private static DateOnly NextMonday(DateOnly from)
    {
        DateOnly day = from;

        while (day.DayOfWeek != DayOfWeek.Monday)
        {
            day = day.AddDays(1);
        }

        return day;
    }

    private static ExpenseClaimRequest Claim() => new()
    {
        Title = "Client dinner",
        Category = ExpenseCategory.Meals,
        Amount = 120m,
        Currency = "GBP",
        Merchant = "The Ivy",
        IncurredOn = Pinned.AddDays(-7),
    };

    private static async Task<Guid> SignatureAsync(ServiceProvider provider) =>
        await UploadAsync(provider, FilePurpose.ApprovalSignature, "signature.png");

    private static async Task<Guid> AttachmentAsync(ServiceProvider provider) =>
        await UploadAsync(provider, FilePurpose.ApprovalAttachment, "receipt.png");

    private static async Task<Guid> UploadAsync(
        ServiceProvider provider,
        FilePurpose purpose,
        string name)
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02];

        FileUploadResult uploaded = await Resolve<IFileUploadService>(provider)
            .UploadAsync(new FileUpload
            {
                Purpose = purpose,
                FileName = name,
                ContentType = "image/png",
                SizeBytes = png.Length,
                Content = new MemoryStream(png),
            });

        Assert.True(uploaded.Succeeded, uploaded.Rejection.ToString());

        return uploaded.File!.Id;
    }
}
