using Motee.Domain.Settings;

namespace Motee.Application.Settings;

public enum SettingsOutcome
{
    Succeeded,
    NotFound,
    Refused,
}

public enum SettingsRefusal
{
    None,
    TurnoverNotADate,
    UnknownFeature,
    UnknownTimeZone,
    UnknownLanguage,
    CoverRatioOutOfRange,
    TooManyHandoverRules,
}

// The tenant-wide configuration behind the settings screen.
//
// Everything here is read by something. The module switches close endpoints,
// the password policy is what the validator applies, and the holiday year is
// the one the leave balances compute against. That was the whole problem with
// this screen: it had twenty controls and four endpoints, and the controls that
// did have somewhere to save to were saving where nothing read.
public interface ISettingsService
{
    Task<ModuleSettings> ModulesAsync(CancellationToken cancellationToken = default);

    Task<SettingsResult<ModuleSettings>> SaveModulesAsync(
        ModuleSettingsRequest request,
        CancellationToken cancellationToken = default);

    Task<PasswordPolicyView> PasswordPolicyAsync(CancellationToken cancellationToken = default);

    Task<SettingsResult<PasswordPolicyView>> SavePasswordPolicyAsync(
        PasswordPolicyRequest request,
        CancellationToken cancellationToken = default);

    Task<HolidayYearSettings> HolidayYearsAsync(CancellationToken cancellationToken = default);

    Task<SettingsResult<HolidayYearSettings>> SaveHolidayYearAsync(
        HolidayYearRequest request,
        CancellationToken cancellationToken = default);

    Task<LeaveCoverSettings> LeaveCoverAsync(CancellationToken cancellationToken = default);

    Task<SettingsResult<LeaveCoverSettings>> SaveLeaveCoverAsync(
        LeaveCoverRequest request,
        CancellationToken cancellationToken = default);

    Task<HandoverPolicyView> HandoverPolicyAsync(CancellationToken cancellationToken = default);

    Task<SettingsResult<HandoverPolicyView>> SaveHandoverPolicyAsync(
        HandoverPolicyRequest request,
        CancellationToken cancellationToken = default);

    Task<SubscriptionView> SubscriptionAsync(CancellationToken cancellationToken = default);

    // The billing history. Empty until a payment provider writes a row, which is the
    // honest state rather than a missing endpoint — the account screen was blurred for
    // want of this.
    Task<IReadOnlyList<SubscriptionInvoiceDto>> InvoicesAsync(
        CancellationToken cancellationToken = default);

    // The stored file id for one invoice's rendered document, or null where the invoice
    // does not exist or nothing has rendered it yet. The controller turns that into a
    // download through the files endpoint, so invoices are served by the same path and
    // the same checks as every other stored file.
    Task<Guid?> InvoiceDocumentAsync(Guid id, CancellationToken cancellationToken = default);
}

public sealed record SettingsResult<T>
{
    public required SettingsOutcome Outcome { get; init; }

    public T? Value { get; init; }

    public SettingsRefusal Refusal { get; init; }

    public bool Succeeded => Outcome == SettingsOutcome.Succeeded;

    public static SettingsResult<T> Ok(T value) =>
        new() { Outcome = SettingsOutcome.Succeeded, Value = value };

    public static SettingsResult<T> Failed(SettingsOutcome outcome) =>
        new() { Outcome = outcome };

    public static SettingsResult<T> Refused(SettingsRefusal refusal) =>
        new() { Outcome = SettingsOutcome.Refused, Refusal = refusal };
}

// ── modules ────────────────────────────────────────────────────────────────

public sealed record ModuleSettings
{
    public required IReadOnlyList<ModuleSettingRow> Modules { get; init; }
}

public sealed record ModuleSettingRow
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Description { get; init; }

    public required bool Enabled { get; init; }

    public required bool ShowInSidebar { get; init; }

    // Switching it off is not offered. There is no product left without
    // employee records, so the screen shows a locked switch rather than one
    // that fails on save.
    public required bool Essential { get; init; }

    // How many permission modules stop answering when this is switched off.
    // Zero means the switch closes nothing — payroll has screens on the
    // frontend and no endpoints here — and the screen can say so instead of
    // offering a control that appears to work.
    public required int ClosesModules { get; init; }
}

public sealed record ModuleSettingsRequest
{
    public required IReadOnlyList<ModuleChoice> Modules { get; init; }
}

public sealed record ModuleChoice
{
    public required string Id { get; init; }

    public required bool Enabled { get; init; }

    public bool ShowInSidebar { get; init; }
}

// ── password policy ────────────────────────────────────────────────────────

public sealed record PasswordPolicyView
{
    public required PasswordPolicy Policy { get; init; }

    // What the sliders may be set to, sent rather than hard-coded in the client
    // so a bound changed here does not need the screen changed too.
    public int MinLengthFloor => PasswordPolicy.MinimumLength;

    public int MinLengthCeiling => PasswordPolicy.MaximumLength;

    public int SessionFloorMinutes => PasswordPolicy.MinimumSessionMinutes;

    public int SessionCeilingMinutes => PasswordPolicy.MaximumSessionMinutes;
}

public sealed record PasswordPolicyRequest
{
    public int MinLength { get; init; } = PasswordPolicy.MinimumLength;

    public bool RequireUppercase { get; init; }

    public bool RequireNumbers { get; init; }

    // The screen's type carries both names for one rule and renders only
    // requireSpecialChars. Either is accepted so neither spelling silently
    // fails to save.
    public bool RequireSymbols { get; init; }

    public bool? RequireSpecialChars { get; init; }

    public int ExpiryDays { get; init; }

    public int PreventReuse { get; init; }

    public int SessionTimeoutMinutes { get; init; } = 60;

    public bool WantsSymbols => RequireSpecialChars ?? RequireSymbols;
}

// ── holiday year ───────────────────────────────────────────────────────────

public sealed record HolidayYearSettings
{
    // The day the year turns over, as a month and day rather than a date: "1
    // April" means every April, not one specific one.
    public required int StartMonth { get; init; }

    public required int StartDay { get; init; }

    public required IReadOnlyList<HolidayYearCycle> Cycles { get; init; }

    // The screen offers Add Cycle, a label box, two date pickers and Set
    // Active. A cycle is twelve months from the turnover, so all four describe
    // the same one number — and the one somebody typed is the one that would be
    // wrong. Sent so the screen can show the cycles as a consequence of the
    // turnover rather than as a list to edit.
    public bool CyclesAreDerived => true;
}

public sealed record HolidayYearRequest
{
    public required int StartMonth { get; init; }

    public required int StartDay { get; init; }
}

// ── leave cover ────────────────────────────────────────────────────────────

// How thin a department may be left before somebody is told.
//
// A warning and never a refusal, which is the whole point of putting it on this screen
// rather than in the leave policy beside the rules that do refuse. The browser had the
// figure hardcoded at three quarters and no company could move it.
public sealed record LeaveCoverSettings
{
    // The share of a department that has to stay at work, as a fraction: 0.75 is three
    // quarters. Sent as a fraction rather than a percentage because that is what the
    // arithmetic uses, and a screen that wants to show 75% can multiply.
    public required decimal MinimumAtWorkRatio { get; init; }

    // What a company gets if it has never said, so the screen can show "default" rather
    // than leaving somebody to wonder whether 0.75 was chosen or inherited.
    public required decimal DefaultRatio { get; init; }
}

public sealed record LeaveCoverRequest
{
    public required decimal MinimumAtWorkRatio { get; init; }
}

// ── exit handover ──────────────────────────────────────────────────────────

// Which leavers hand over before they go.
//
// The browser decided this by looking for words like "manager" and "engineer" in the job
// title, against a regular expression compiled into the client — so nobody could see the
// rule and no company could change it. Asked once, when an exit starts, and stored on
// that exit: editing it governs the exits opened afterwards and never reaches back into
// one whose last day is Friday. HR can still turn a single exit's handover on or off,
// because any rule written in advance has an exception somebody has to make at the time.
public sealed record HandoverPolicyView
{
    public required bool EveryLeaver { get; init; }

    public required IReadOnlyList<string> Grades { get; init; }

    public required IReadOnlyList<string> JobTitleWords { get; init; }

    // What the browser used to have compiled in, so a screen can offer "put the old list
    // back" rather than leaving somebody to retype fifteen words.
    public required IReadOnlyList<string> DefaultJobTitleWords { get; init; }

    public required int MaxRules { get; init; }

    public required int MaxRuleLength { get; init; }
}

// Every field replaces rather than merges: an empty list is a company saying "go by grade
// instead", which a merge could never express.
public sealed record HandoverPolicyRequest
{
    public bool EveryLeaver { get; init; }

    public IReadOnlyList<string> Grades { get; init; } = [];

    public IReadOnlyList<string> JobTitleWords { get; init; } = [];
}

// ── subscription ───────────────────────────────────────────────────────────

public sealed record SubscriptionView
{
    public required string CompanyName { get; init; }

    public required string Plan { get; init; }

    public required string PlanLabel { get; init; }

    public required string Status { get; init; }

    public DateTimeOffset? TrialEndsAt { get; init; }

    public string? BillingEmail { get; init; }

    // Counted from the accounts that exist. The screen's demo data carries a
    // stored usedSeats, which is a number that disagrees with the user list the
    // moment somebody is deactivated.
    public required int UsedSeats { get; init; }

    // Null, and null is the honest answer: nothing in this product stores a
    // seat allowance. The screen draws "64 of 100" from demo data, and a made-up
    // ceiling is worse than no ceiling — somebody plans a hiring round against
    // it.
    public int? SeatLimit { get; init; }

    // Whether there is any billing history to show.
    //
    // Was a hard-coded false, with a comment saying there was no invoice table. There
    // is one now, and the endpoints to read it — but nothing writes a row yet, because
    // no payment provider is wired in. So this is counted rather than asserted: the
    // screen can say where invoices come from instead of rendering an empty table that
    // reads as a fault, and it starts showing them the day billing lands without
    // another change here.
    public bool InvoicesAvailable { get; init; }
}

public sealed record SubscriptionInvoiceDto
{
    public required Guid Id { get; init; }

    public required string Number { get; init; }

    public required DateOnly PeriodStart { get; init; }

    public required DateOnly PeriodEnd { get; init; }

    public required DateOnly IssuedOn { get; init; }

    public DateOnly? DueOn { get; init; }

    // Minor units, like every other money figure here: 1250 pence, not 12.50. A client
    // that wants 12.50 divides by the currency's own exponent, which it knows.
    public required long AmountMinor { get; init; }

    public required long TaxMinor { get; init; }

    public required long TotalMinor { get; init; }

    public required string Currency { get; init; }

    public required InvoiceStatus Status { get; init; }

    public DateOnly? PaidOn { get; init; }

    // Derived, because both halves move: an invoice falls overdue with the calendar,
    // and a stored flag would be true for ever once set.
    public required bool IsOverdue { get; init; }

    // Whether there is a document to download, so the screen can grey the button rather
    // than offer one that answers not found.
    public required bool HasDocument { get; init; }
}
