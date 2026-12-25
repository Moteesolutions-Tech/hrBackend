using Motee.Domain.Common;

namespace Motee.Domain.Recruitment;

// What a company wants to happen automatically once a candidate says yes.
//
// One row per tenant, and deliberately not folded into TenantSettings: that
// record is read on almost every request in the product, and this is read when
// an offer is accepted — a few times a week at a busy company. Putting it there
// would carry a recruitment preference through the hot path of every call, for
// the same reason the attendance policies sit beside it rather than in it.
public class RecruitmentSettings : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // Whether accepting an offer also starts onboarding.
    //
    // Off until somebody turns it on. Creating an employee record, issuing a
    // join token and emailing a stranger are not things to begin doing on a
    // company's behalf because they upgraded — and a company that has not
    // chosen is a company that has not consented to the email going out.
    //
    // With it on, the accept does the hire and the handover in one call. With
    // it off, send-to-onboarding stays exactly as it is, which is what every
    // company using the product today is relying on.
    public bool AutoOnboardOnAccept { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
