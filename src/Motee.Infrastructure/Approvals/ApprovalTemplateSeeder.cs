using Motee.Domain.Approvals;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Approvals;

// The approval chains a new tenant starts with.
//
// One, not ten. A company opening the workflows screen to find templates for expense
// claims and job vacancies — neither of which the product does yet — learns that the
// screen lies, and stops reading it. A category gets a default when the module that
// starts it exists.
//
// Seeded as tenant-owned rather than system: like the access levels, this is a starting
// point companies edit freely. Reserving IsSystem for chains we genuinely must protect
// keeps "copy it and edit the copy" a meaningful instruction rather than a routine tax.
internal sealed class ApprovalTemplateSeeder(MoteeDbContext dbContext, TimeProvider timeProvider)
{
    // financeAccessLevelId names the level the expense chain's second step asks. Passed
    // in rather than looked up, because the levels are seeded in the same transaction
    // and are not queryable yet.
    public void Seed(
        Guid tenantId,
        Guid? financeAccessLevelId = null,
        Guid? hrAccessLevelId = null,
        Guid? hrManagerAccessLevelId = null)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();

        SeedOnboarding(tenantId, now);
        SeedExpenseClaim(tenantId, now, financeAccessLevelId);
        SeedWorkforceRequest(tenantId, now, financeAccessLevelId);
        SeedLoanRequest(tenantId, now, financeAccessLevelId, hrAccessLevelId);
        SeedLeaveRequest(tenantId, now, hrManagerAccessLevelId);
        SeedSalaryChange(tenantId, now, financeAccessLevelId, hrAccessLevelId);
        SeedOffboardingClearance(tenantId, now, hrAccessLevelId);
        SeedBranchMove(tenantId, now, hrAccessLevelId);
    }

    // The line manager, then HR Admin.
    //
    // Seeded rather than left to be configured, because BranchMoveService refuses a move
    // with no chain — the salary reading, not the exit one: nothing has happened yet that
    // the company must record, so refusing costs nothing but a configuration step, while
    // a move stuck pending with no approver both lies on the record and blocks the next
    // request. With nothing seeded that would be every new company.
    //
    // HR Admin rather than HR Manager, matching the money chains, because a transfer can
    // carry a new title and a new reporting line with it.
    private void SeedBranchMove(Guid tenantId, DateTimeOffset now, Guid? hrAccessLevelId)
    {
        Guid templateId = Guid.NewGuid();

        dbContext.ApprovalTemplates.Add(new ApprovalTemplate
        {
            Id = templateId,
            TenantId = tenantId,
            DocumentType = ApprovalDocumentTypes.BranchMove,
            Name = "Standard branch move",
            Description = "The line manager agrees the move, then HR checks the posting, "
                + "the title and the reporting line that come with it.",
            IsDefault = true,
            IsSystem = false,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        });

        // Optional, like every line-manager step here: somebody who reports to nobody yet
        // is ordinary in a young company, and a required step would strand their transfer
        // behind a person who does not exist.
        Add(
            templateId,
            tenantId,
            0,
            "Line manager approval",
            ApproverResolver.LineManager,
            required: false);

        if (hrAccessLevelId is Guid hr)
        {
            Add(
                templateId,
                tenantId,
                1,
                "HR review",
                ApproverResolver.Role,
                required: true,
                roleId: hr);
        }
    }

    // The line manager, then HR Admin.
    //
    // Two steps, and deliberately shorter than the salary chain: a resignation has
    // already happened. Nobody is deciding whether the person may leave — they are
    // deciding whether the company accepts the date and is ready to start the exit work,
    // which is a question for the person they report to and then for HR.
    //
    // HR Admin rather than HR Manager, matching the money chains, because an exit touches
    // final pay and the access that goes with it.
    //
    // Unlike the salary chain, OffboardingService does not refuse an exit when this
    // resolves to nobody — it falls back to the single approval the module has always
    // had. A raise can wait for a chain to be configured; a resignation cannot, because
    // it is a fact that has already occurred and refusing to record it helps nobody.
    private void SeedOffboardingClearance(
        Guid tenantId,
        DateTimeOffset now,
        Guid? hrAccessLevelId)
    {
        Guid templateId = Guid.NewGuid();

        dbContext.ApprovalTemplates.Add(new ApprovalTemplate
        {
            Id = templateId,
            TenantId = tenantId,
            DocumentType = ApprovalDocumentTypes.OffboardingClearance,
            Name = "Standard exit approval",
            Description = "The line manager accepts the notice, then HR approves the exit.",
            IsDefault = true,
            IsSystem = false,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        });

        // Optional, like every positional step here: a leaver who reports to nobody is
        // ordinary, and a required step would leave their exit waiting on a person who
        // does not exist while their last day arrives anyway.
        Add(
            templateId,
            tenantId,
            0,
            "Line manager approval",
            ApproverResolver.LineManager,
            required: false);

        if (hrAccessLevelId is Guid hr)
        {
            Add(
                templateId,
                tenantId,
                1,
                "HR approval",
                ApproverResolver.Role,
                required: true,
                roleId: hr);
        }
    }

    // The line manager, then HR, then Finance.
    //
    // Modelled on the headcount chain rather than the expense one, for the reason
    // written there: an expense claim is spending that has already happened, and a
    // salary is a cost the company takes on indefinitely. Three steps because three
    // different questions are being asked — whether the person has earned it, whether
    // the policy allows it, and whether the budget carries it.
    //
    // CompensationService refuses a change outright when this resolves to nobody,
    // which is the expense-claim reading rather than the leave one: nothing is waiting
    // on the request except somebody's pay, and a change left pending for ever would
    // show on their record as a raise in progress that no one can finish.
    // HR Admin rather than HR Manager, unlike the leave chain. Two reasons, and they
    // agree: this is a money chain, so it follows the loan chain, which asks HR Admin
    // too — and employee.pay is held by HR Admin, Finance, Executive and Auditor, not by
    // HR Manager. Routing the pay-policy step to a level that cannot open a pay screen
    // would ask somebody to approve a figure the product will not show them.
    private void SeedSalaryChange(
        Guid tenantId,
        DateTimeOffset now,
        Guid? financeAccessLevelId,
        Guid? hrAccessLevelId)
    {
        Guid templateId = Guid.NewGuid();

        dbContext.ApprovalTemplates.Add(new ApprovalTemplate
        {
            Id = templateId,
            TenantId = tenantId,
            DocumentType = ApprovalDocumentTypes.SalaryChange,
            Name = "Standard salary change",
            Description = "The line manager puts the case, HR checks it against the "
                + "pay policy, then Finance signs off the cost.",
            IsDefault = true,
            IsSystem = false,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        });

        // Optional, like every line-manager step here: somebody who reports to nobody
        // yet is ordinary in a young company, and a required step would strand their
        // raise behind a person who does not exist.
        Add(
            templateId,
            tenantId,
            0,
            "Line manager approval",
            ApproverResolver.LineManager,
            required: false);

        int sequence = 1;

        if (hrAccessLevelId is Guid hr)
        {
            Add(
                templateId,
                tenantId,
                sequence++,
                "HR review",
                ApproverResolver.Role,
                required: true,
                roleId: hr);
        }

        if (financeAccessLevelId is Guid finance)
        {
            Add(
                templateId,
                tenantId,
                sequence,
                "Budget sign-off",
                ApproverResolver.Role,
                required: true,
                roleId: finance);
        }
    }

    // The line manager, then HR.
    //
    // This one is not a convenience. LeaveRequestService treats "no chain configured" as
    // "approve it on submission" — the least bad reading of a company that has not set
    // one up, but with nothing seeded here it was every new company, so every holiday
    // self-approved and no manager ever saw one. The absence was the bug.
    //
    // Line manager first because they are the person who knows whether the team can
    // spare them, and HR second because they are the ones who know the policy. That is
    // also the order the frontend's chain builder teaches.
    private void SeedLeaveRequest(
        Guid tenantId,
        DateTimeOffset now,
        Guid? hrManagerAccessLevelId)
    {
        Guid templateId = Guid.NewGuid();

        dbContext.ApprovalTemplates.Add(new ApprovalTemplate
        {
            Id = templateId,
            TenantId = tenantId,
            DocumentType = ApprovalDocumentTypes.LeaveRequest,
            Name = "Standard leave request",
            Description = "The line manager agrees the dates, then HR checks them "
                + "against the policy.",
            IsDefault = true,
            IsSystem = false,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        });

        // Optional, for the reason the onboarding chain's department-head step is: an
        // employee with no line manager recorded is ordinary in a young company, and a
        // required step there leaves every one of their requests stuck behind a person
        // who does not exist. Required, it would accept the booking and then block it
        // for ever — visibly, but with nobody able to clear it.
        //
        // Skipped rather than stuck means the request falls through to HR, which is the
        // right answer for somebody who reports to nobody yet.
        Add(
            templateId,
            tenantId,
            0,
            "Line manager approval",
            ApproverResolver.LineManager,
            required: false);

        // Also optional, unlike the money chains' Finance step. Leave is the
        // highest-volume request in the product and nothing irreversible happens when it
        // is granted, so a company with nobody holding HR Manager should still be able to
        // take a holiday. Required here would hold up every booking behind a job nobody
        // has yet.
        if (hrManagerAccessLevelId is Guid hrManager)
        {
            Add(
                templateId,
                tenantId,
                1,
                "HR review",
                ApproverResolver.Role,
                required: false,
                roleId: hrManager);
        }
    }

    // Line manager, HR, then Finance — the chain the loan form tells the
    // applicant to expect.
    //
    // Three steps because three different questions are being asked, and only
    // one of them is about money: the manager knows whether the person can
    // carry the deduction, HR knows whether the company's loan policy allows
    // it, and Finance knows whether the cash is there. Collapsing them would
    // make one of those answers nobody's.
    private void SeedLoanRequest(
        Guid tenantId,
        DateTimeOffset now,
        Guid? financeAccessLevelId,
        Guid? hrAccessLevelId)
    {
        Guid templateId = Guid.NewGuid();

        dbContext.ApprovalTemplates.Add(new ApprovalTemplate
        {
            Id = templateId,
            TenantId = tenantId,
            DocumentType = ApprovalDocumentTypes.LoanRequest,
            Name = "Standard loan request",
            Description = "The line manager and HR agree the request, "
                + "then Finance releases the money.",
            IsDefault = true,
            IsSystem = false,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        });

        Add(
            templateId,
            tenantId,
            0,
            "Line manager approval",
            ApproverResolver.LineManager,
            required: true);

        int sequence = 1;

        if (hrAccessLevelId is Guid hr)
        {
            Add(
                templateId,
                tenantId,
                sequence++,
                "HR review",
                ApproverResolver.Role,
                required: true,
                roleId: hr);
        }

        // Required where the level exists, for the same reason the expense
        // chain's is: this is money leaving the company, and a step that could
        // be skipped for want of a configured person is a step that releases
        // cash nobody checked.
        if (financeAccessLevelId is Guid finance)
        {
            Add(
                templateId,
                tenantId,
                sequence,
                "Finance release",
                ApproverResolver.Role,
                required: true,
                roleId: finance);
        }
    }

    // Line manager, department head, then Finance for the money.
    //
    // Longer than the expense chain on purpose: an expense claim is spending
    // that has already happened, and a headcount request is a salary the
    // company takes on indefinitely. Finance is required where the level
    // exists, because the budget commitment is the whole point of asking.
    private void SeedWorkforceRequest(
        Guid tenantId,
        DateTimeOffset now,
        Guid? financeAccessLevelId)
    {
        Guid templateId = Guid.NewGuid();

        dbContext.ApprovalTemplates.Add(new ApprovalTemplate
        {
            Id = templateId,
            TenantId = tenantId,
            DocumentType = ApprovalDocumentTypes.WorkforceRequest,
            Name = "Standard headcount request",
            Description = financeAccessLevelId is null
                ? "The line manager and the department head agree the headcount."
                : "The line manager and department head agree the headcount, "
                    + "then Finance signs off the budget.",
            IsDefault = true,
            IsSystem = false,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        });

        Add(
            templateId,
            tenantId,
            0,
            "Line manager approval",
            ApproverResolver.LineManager,
            required: true);

        // Optional for the same reason onboarding's is: a department with no
        // head recorded is ordinary in a young company, and a required step
        // there would strand every request behind somebody who does not exist.
        Add(
            templateId,
            tenantId,
            1,
            "Department head approval",
            ApproverResolver.DepartmentHead,
            required: false);

        if (financeAccessLevelId is Guid finance)
        {
            Add(
                templateId,
                tenantId,
                2,
                "Budget sign-off",
                ApproverResolver.Role,
                required: true,
                roleId: finance);
        }
    }

    // Line manager validates it, Finance pays it. Both steps required: an expense is
    // money leaving the company, and a chain where either could be skipped for want of
    // a configured person is a chain that pays claims nobody checked.
    //
    // The second step asks a level rather than a person, so it keeps working as
    // finance staff come and go — and it is why the step is added only when the level
    // exists. A role step pointing at nothing would resolve to nobody and block every
    // claim, which is worse than the one-step chain a tenant without Finance gets.
    private void SeedExpenseClaim(Guid tenantId, DateTimeOffset now, Guid? financeAccessLevelId)
    {
        Guid templateId = Guid.NewGuid();

        dbContext.ApprovalTemplates.Add(new ApprovalTemplate
        {
            Id = templateId,
            TenantId = tenantId,
            DocumentType = ApprovalDocumentTypes.ExpenseClaim,
            Name = "Standard expense claim",
            Description = financeAccessLevelId is null
                ? "The line manager validates the claim."
                : "The line manager validates the claim, then Finance pays it.",
            IsDefault = true,
            IsSystem = false,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        });

        Add(templateId, tenantId, 0, "Validate expense", ApproverResolver.LineManager, required: true);

        if (financeAccessLevelId is Guid finance)
        {
            Add(
                templateId,
                tenantId,
                1,
                "Reimburse claim",
                ApproverResolver.Role,
                required: true,
                roleId: finance);
        }
    }

    private void SeedOnboarding(Guid tenantId, DateTimeOffset now)
    {
        Guid templateId = Guid.NewGuid();

        // Line manager, then department head. The order most companies actually use, and
        // both rules resolve without any configuration — a chain naming specific people
        // would be wrong for every tenant on the day it was written.
        dbContext.ApprovalTemplates.Add(new ApprovalTemplate
        {
            Id = templateId,

            // Set explicitly: registration runs before any tenant is current, so the
            // context has nothing to stamp these from.
            TenantId = tenantId,
            DocumentType = ApprovalDocumentTypes.Onboarding,
            Name = "Standard onboarding",
            Description = "Line manager approves, then the department head.",
            IsDefault = true,
            IsSystem = false,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        });

        Add(templateId, tenantId, 0, "Line manager approval", ApproverResolver.LineManager, required: true);

        // Optional on purpose. A department with no head recorded is ordinary in a young
        // company, and a required step there would leave every onboarding stuck behind a
        // person who does not exist. Optional means it is skipped, with the reason
        // written on the step, and the chain completes.
        Add(templateId, tenantId, 1, "Department head approval", ApproverResolver.DepartmentHead, required: false);
    }

    private void Add(
        Guid templateId,
        Guid tenantId,
        int sequence,
        string label,
        ApproverResolver approver,
        bool required,
        Guid? roleId = null) =>
        dbContext.ApprovalTemplateSteps.Add(new ApprovalTemplateStep
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            TemplateId = templateId,
            Sequence = sequence,
            Label = label,
            Approver = approver,
            Required = required,

            // Only meaningful for a Role step, and null for the positional rules —
            // which is what the resolver checks before asking who holds it.
            RoleId = roleId,
        });
}
