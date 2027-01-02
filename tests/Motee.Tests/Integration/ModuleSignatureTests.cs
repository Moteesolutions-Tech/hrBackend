using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Approvals;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Expenses;
using Motee.Application.Files;
using Motee.Application.Leave;
using Motee.Application.Loans;
using Motee.Application.Offboarding;
using Motee.Application.Organisation;
using Motee.Application.Sickness;
using Motee.Domain.Approvals;
using Motee.Domain.Employees;
using Motee.Domain.Expenses;
using Motee.Domain.Files;
using Motee.Domain.Leave;
using Motee.Domain.Loans;
using Motee.Domain.Offboarding;
using Motee.Domain.Organisation;
using Motee.Domain.Sickness;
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

        // SignatureRequired rather than NoApprovalChain, which is what this used to
        // report. The chain exists; it asked for something. Telling the claimant there
        // was no chain sent them to check a workflow they had no part in configuring.
        Assert.Equal(ExpenseOutcome.SignatureRequired, refused.Outcome);
        Assert.Contains("signed", refused.Reason!, StringComparison.OrdinalIgnoreCase);

        Guid signature = await SignatureAsync(provider);

        ExpenseResult submitted = await claims.SubmitAsync(id, signature);

        Assert.True(submitted.Succeeded, $"{submitted.Outcome} / {submitted.Reason}");
        Assert.Equal(ExpenseStatus.Submitted, submitted.Claim!.Status);
        Assert.Equal(signature, submitted.Claim.Review!.SubmitterSignatureFileId);
    }

    // ── turning it back off ─────────────────────────────────────────────────
    //
    // Reported from the frontend: PUT /approval-templates/{id} with the three signature
    // flags false answers 200 and signing stays on. Written to find out whether the
    // update is the thing at fault, because the alternative — a second template holding
    // the default for the same type — looks identical from outside and is fixed in a
    // completely different place.

    [SkippableFact]
    public async Task SigningCanBeTurnedBackOffOnceItIsOn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.LeaveRequest);

        Assert.False((await BookAsync(provider)).Succeeded);

        await SigningChainAsync(provider, ApprovalDocumentTypes.LeaveRequest, signs: false);

        IApprovalTemplateService templates = Resolve<IApprovalTemplateService>(provider);

        ApprovalTemplateDto template = Assert.Single(
            await templates.ListAsync(ApprovalDocumentTypes.LeaveRequest));

        // Read back off, which is the half the client can see.
        Assert.False(template.Signatures.SubmitterSigns);
        Assert.False(template.Signatures.ReviewerSigns);
        Assert.False(template.Signatures.PlaceOnDocument);

        // And off in the engine, which is the half that matters. A 200 with the flag
        // still in force is the complaint.
        LeaveRequestResult booked = await BookAsync(provider);

        Assert.True(booked.Succeeded, $"{booked.Outcome} / {booked.Reason}");
    }

    // The same bug, the other rule set. Nobody reported this one, which is the reason to
    // test it: "attachments required" was equally unturnoffable, because it is the same
    // three lines of mapping over a different owned record.
    [SkippableFact]
    public async Task AndSoCanARequiredAttachment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        IApprovalTemplateService templates = Resolve<IApprovalTemplateService>(provider);

        Guid id = Assert.Single(
            await templates.ListAsync(ApprovalDocumentTypes.LeaveRequest)).Id;

        Assert.True((await templates.UpdateAsync(id, Chain(
            attachments: new AttachmentRules { Allowed = true, Required = true }))).Succeeded);

        Assert.True(
            (await templates.GetAsync(id))!.Attachments.Required);

        Assert.True((await templates.UpdateAsync(id, Chain(
            attachments: AttachmentRules.None))).Succeeded);

        ApprovalTemplateDto off = (await templates.GetAsync(id))!;

        Assert.False(off.Attachments.Required);
        Assert.False(off.Attachments.Allowed);
    }

    // The other way the same symptom arises, and the one nothing about the update would
    // fix: two templates for the type, the edited one not the default. The engine reads
    // the default, so turning signing off on the other changes nothing — correctly.
    [SkippableFact]
    public async Task ASecondTemplateIsNotTheOneTheEngineReads()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.LeaveRequest);

        IApprovalTemplateService templates = Resolve<IApprovalTemplateService>(provider);

        ApprovalTemplateResult spare = await templates.CreateAsync(new ApprovalTemplateRequest
        {
            DocumentType = ApprovalDocumentTypes.LeaveRequest,
            Name = "Spare route",
            IsDefault = false,
            Signatures = SignatureRules.None,
            Steps =
            [
                new ApprovalTemplateStepRequest
                {
                    Label = "Line manager",
                    Approver = ApproverResolver.LineManager,
                    Required = true,
                },
            ],
        });

        Assert.True(spare.Succeeded, spare.Outcome.ToString());

        // The spare asks for no signature and the default still does, so the booking is
        // still refused. Whoever edited the spare saw a 200 and no change in behaviour.
        Assert.False((await BookAsync(provider)).Succeeded);
    }

    // ── the modules that swallowed the refusal ──────────────────────────────
    //
    // Reported from the frontend: with "the submitter must sign" on, a loan, an absence
    // and an exit were all saved anyway and the answer came back a success. Nobody was
    // told a signature was wanted, and the record went on to be decided by hand — which
    // is the exact bypass the setting exists to prevent. "Every loan must be signed"
    // had become "every loan must be signed unless you leave the signature out".
    //
    // Three different ways of swallowing it, one cause: each treated every failure to
    // start a chain as "this company has not configured one". That fallback is right —
    // see ApprovalStartFailures — for a missing template or a step that resolves to
    // nobody, because an administrator has to fix those and the person submitting
    // cannot. A missing declaration is the opposite.

    [SkippableFact]
    public async Task ALoanIsRefusedRatherThanRecordedWhenItShouldHaveBeenSigned()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.LoanRequest);

        LoanResult asked = await Resolve<ILoanService>(provider).RequestAsync(Loan());

        Assert.Equal(LoanOutcome.SignatureRequired, asked.Outcome);

        // The whole point: nothing on the register. It used to answer 201 with the loan
        // in it and no approval behind it.
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Empty(await read.EmployeeLoans.ToListAsync());
    }

    [SkippableFact]
    public async Task AndTheLoanIsRecordedWhenTheRequestCarriesASignature()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.LoanRequest);

        LoanResult asked = await Resolve<ILoanService>(provider)
            .RequestAsync(Loan(await SignatureAsync(provider)));

        Assert.True(asked.Succeeded, $"{asked.Outcome} / {asked.Reason}");
        Assert.NotNull(asked.Loan!.ApprovalInstanceId);
    }

    [SkippableFact]
    public async Task AnAbsenceIsRefusedRatherThanRecordedWhenItShouldHaveBeenSigned()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.SicknessAbsence);

        SicknessResult logged = await Resolve<ISicknessService>(provider)
            .ReportAsync(Absence());

        Assert.Equal(SicknessOutcome.SignatureRequired, logged.Outcome);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Empty(await read.SicknessRecords.ToListAsync());
    }

    [SkippableFact]
    public async Task AndTheAbsenceIsRecordedWhenTheReportCarriesASignature()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.SicknessAbsence);

        SicknessResult logged = await Resolve<ISicknessService>(provider)
            .ReportAsync(Absence(await SignatureAsync(provider)));

        Assert.True(logged.Succeeded, $"{logged.Outcome} / {logged.Reason}");

        // The absence DTO does not carry the chain's id, so the row answers it.
        Assert.NotNull(await ChainOfAbsenceAsync(logged.Record!.Id));
    }

    [SkippableFact]
    public async Task AnExitIsRefusedRatherThanStartedWhenItShouldHaveBeenSigned()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.OffboardingClearance);

        OffboardingResult started = await Resolve<IOffboardingService>(provider)
            .InitiateAsync(Exit());

        Assert.Equal(OffboardingOutcome.SignatureRequired, started.Outcome);

        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        Assert.Empty(await read.OffboardingRecords.ToListAsync());

        // An exit writes three things, and a refusal has to leave none of them: no
        // record, no clearance checklist, and nothing on the employee saying they are
        // on their way out. Unwinding those after the fact is why the chain is now
        // asked before any of them are written.
        Assert.Empty(await read.OffboardingClearance.ToListAsync());

        Assert.Equal(
            EmployeeStatus.Active,
            await read.Employees
                .Where(employee => employee.Id == _filerId)
                .Select(employee => employee.Status)
                .FirstAsync());
    }

    [SkippableFact]
    public async Task AndTheExitStartsWhenTheFormCarriesASignature()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.OffboardingClearance);

        OffboardingResult started = await Resolve<IOffboardingService>(provider)
            .InitiateAsync(Exit(await SignatureAsync(provider)));

        Assert.True(started.Succeeded, $"{started.Outcome} / {started.Reason}");
        Assert.NotNull(started.Record!.ApprovalInstanceId);
    }

    // The other half of the rule, and the one the long comments in those services are
    // about: a company with no chain at all still records the absence. The person is
    // already off, and losing the only record of it to punish a configuration gap
    // nobody at the keyboard can close would be worse than the gap.
    [SkippableFact]
    public async Task AnAbsenceIsStillRecordedWhenTheCompanyHasNoChainForIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await NoChainAsync(provider, ApprovalDocumentTypes.SicknessAbsence);

        SicknessResult logged = await Resolve<ISicknessService>(provider)
            .ReportAsync(Absence());

        Assert.True(logged.Succeeded, $"{logged.Outcome} / {logged.Reason}");
        Assert.Null(await ChainOfAbsenceAsync(logged.Record!.Id));
    }

    // And so does a loan, which is the case the old code was written for and the one it
    // was still right about.
    [SkippableFact]
    public async Task AndALoanIsStillRecordedWhenTheCompanyHasNoChainForIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await NoChainAsync(provider, ApprovalDocumentTypes.LoanRequest);

        LoanResult asked = await Resolve<ILoanService>(provider).RequestAsync(Loan());

        Assert.True(asked.Succeeded, $"{asked.Outcome} / {asked.Reason}");
        Assert.Null(asked.Loan!.ApprovalInstanceId);
    }

    // ── telling the form before it submits ──────────────────────────────────
    //
    // The refusal is the safety net. The fix is that a module's own page can read the
    // rule before anybody fills the form in, which it could not: document-types listed
    // only the types POST /approvals can raise, so a loan page had no way to learn its
    // company asks for a signature until it had already been refused one.

    [SkippableFact]
    public async Task ThePagesThatStartTheirOwnChainsCanReadTheRulesFirst()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.LoanRequest);
        await SigningChainAsync(provider, ApprovalDocumentTypes.SicknessAbsence);

        IReadOnlyList<RaisableTypeDto> types = await Resolve<IApprovalService>(provider)
            .DocumentTypesAsync();

        RaisableTypeDto loan = Assert.Single(
            types, type => type.Key == ApprovalDocumentTypes.LoanRequest);

        Assert.True(loan.Signatures.SubmitterSigns);

        // Listed, and marked as not raisable from the generic request form. A picker
        // offering "new request" filters on this; the loan page reads its own row.
        Assert.False(loan.Raisable);

        RaisableTypeDto absence = Assert.Single(
            types, type => type.Key == ApprovalDocumentTypes.SicknessAbsence);

        Assert.True(absence.Signatures.SubmitterSigns);
        Assert.False(absence.Raisable);
    }

    // Listing them is not the same as letting the intake form raise them, and that rule
    // is enforced where it belongs rather than by the list hiding them.
    [SkippableFact]
    public async Task ButTheIntakeFormStillCannotRaiseOneOfThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await SigningChainAsync(provider, ApprovalDocumentTypes.LoanRequest);

        ApprovalResult raised = await Resolve<IApprovalService>(provider)
            .RaiseAsync(new RaiseApprovalRequest
            {
                DocumentType = ApprovalDocumentTypes.LoanRequest,
                Title = "A loan, by the back door",
            });

        Assert.Equal(ApprovalOutcome.NotAllowed, raised.Outcome);
    }

    // A type a chain was never configured for is not offered at all, raisable or not.
    // Offering one would be a form that always comes back "no approval chain is
    // configured for this".
    [SkippableFact]
    public async Task ATypeWithNoChainIsNotOfferedEitherWay()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await NoChainAsync(provider, ApprovalDocumentTypes.LoanRequest);

        IReadOnlyList<RaisableTypeDto> types = await Resolve<IApprovalService>(provider)
            .DocumentTypesAsync();

        Assert.DoesNotContain(types, type => type.Key == ApprovalDocumentTypes.LoanRequest);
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

    // Salary advance, because it is the one loan type both countries offer and this
    // tenant is a UK one.
    private LoanRequest Loan(Guid? signatureFileId = null) => new()
    {
        EmployeeId = _filerId,
        LoanType = LoanType.SalaryAdvance,
        Amount = 500m,
        RepaymentMonths = 5,
        Purpose = "Rail season ticket",
        SignatureFileId = signatureFileId,
    };

    private SicknessRequest Absence(Guid? signatureFileId = null) => new()
    {
        EmployeeId = _filerId,
        StartDate = Pinned.AddDays(-2),
        EndDate = Pinned.AddDays(-1),
        Reason = SicknessReason.ColdOrFlu,
        SignatureFileId = signatureFileId,
    };

    private InitiateOffboardingRequest Exit(Guid? signatureFileId = null) => new()
    {
        EmployeeId = _filerId,
        ExitReason = ExitReason.Resignation,
        LastWorkingDate = Pinned.AddDays(30),
        SignatureFileId = signatureFileId,
    };

    private async Task<Guid?> ChainOfAbsenceAsync(Guid recordId)
    {
        await using MoteeDbContext read = fixture.CreateContext(_tenantId);

        return await read.SicknessRecords
            .Where(record => record.Id == recordId)
            .Select(record => record.ApprovalInstanceId)
            .FirstAsync();
    }

    private static ApprovalTemplateRequest Chain(
        SignatureRules? signatures = null,
        AttachmentRules? attachments = null) => new()
    {
        DocumentType = ApprovalDocumentTypes.LeaveRequest,
        Name = "Sign-off",
        IsDefault = true,
        Signatures = signatures ?? SignatureRules.None,
        Attachments = attachments ?? AttachmentRules.None,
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

    // Takes away whatever chain the seeder configured for a type, so the module meets
    // the case its fallback was written for: a company that has set nothing up.
    private static async Task NoChainAsync(ServiceProvider provider, string documentType)
    {
        IApprovalTemplateService templates = Resolve<IApprovalTemplateService>(provider);

        foreach (ApprovalTemplateDto template in await templates.ListAsync(documentType))
        {
            Assert.Equal(
                ApprovalTemplateOutcome.Succeeded,
                await templates.DeleteAsync(template.Id));
        }

        Assert.Empty(await templates.ListAsync(documentType));
    }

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
