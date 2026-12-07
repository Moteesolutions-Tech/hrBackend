namespace Motee.Domain.Notifications;

// Who a scheme's notify list is pointing at.
//
// Resolved against the record rather than looked up as a role: two of these mean a
// particular person, and the rest mean whoever holds something right now.
public enum NotifyParty
{
    // The employee the record is about.
    Subject,

    // Their manager, not everybody holding the Line Manager access level.
    LineManager,

    // The colleague covering a leave request, where one was named.
    Relief,

    // Whoever can act on the approval currently in flight for this record —
    // the named approver of the step, or the queue of an access level the step
    // points at.
    Approvers,

    HrManagers,

    HrAdmins,

    Payroll,

    // The account owner, who holds no access level at all since the owner
    // separation and so is reachable no other way.
    Owner,
}

// The recipient tokens a leave or sickness scheme stores, and what each one means.
//
// Four lists across the two scheme types — notifyOnSick, notifyOnReturn,
// notifyOnRequest, notifyOnApproval — each a list of strings saved by a role
// picker in the scheme builder. Every one of them was stored, returned on a read,
// and read by nothing.
//
// Declared here rather than mapped in whichever service needs it, because the two
// vocabularies genuinely do not line up. The client's picker names nine roles for
// sickness and seven for leave, grown from its demo data; this side has nine
// access-level templates, and a tenant renames and deactivates those freely. One
// table means one answer to "who is hr_contact", and a token nobody has mapped
// reaches nobody rather than the nearest-looking match.
public static class NotifyAudience
{
    private static readonly IReadOnlyDictionary<string, NotifyParty[]> Parties =
        new Dictionary<string, NotifyParty[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["employee"] = [NotifyParty.Subject],
            ["line_manager"] = [NotifyParty.LineManager],
            ["relief"] = [NotifyParty.Relief],
            ["approver"] = [NotifyParty.Approvers],

            // HR Manager is the seeded level for day-to-day people operations,
            // which is what a company picking "HR Contact" is asking for. HR
            // Admin owns the system end to end and is the separate token below.
            ["hr_contact"] = [NotifyParty.HrManagers],
            ["hr_admin"] = [NotifyParty.HrAdmins],

            // No such level exists here. It is a variant of HR Admin in the
            // client's demo data, told apart by what it can see rather than by
            // who holds it, so this resolves to the HR admins: it over-notifies
            // by exactly the people hr_admin would reach anyway.
            ["hr_admin_no_payroll"] = [NotifyParty.HrAdmins],

            // Seeded as "Payroll & Finance".
            ["payroll"] = [NotifyParty.Payroll],

            // The only token that reaches past the access levels, because the
            // owner holds none and is who a company means by it.
            ["administrator"] = [NotifyParty.HrAdmins, NotifyParty.Owner],

            // Known and deliberately empty. An occupational health clinician is
            // not a user of this product — the health module is structural about
            // it, naming the owner of a waiting stage in words rather than as a
            // person "because at some stages it is the clinician, who is not in
            // this system at all". Mapping this to HR would send somebody's
            // sickness absence to a group the company did not pick.
            ["oh_provider"] = [],
        };

    // Whether the token is one we have decided about. Distinct from resolving to
    // somebody: oh_provider is known and reaches nobody. A test over the client's
    // two pickers asserts this for every token they offer, so a token added there
    // fails a build rather than quietly notifying nobody.
    public static bool IsKnown(string? token) =>
        !string.IsNullOrWhiteSpace(token) && Parties.ContainsKey(token.Trim());

    // The parties a stored list points at.
    //
    // Read loosely because a client wrote these: trimmed, case-insensitive, and an
    // unrecognised token is skipped rather than throwing. A scheme saved by a
    // newer client than this server should still notify the people it can.
    public static IReadOnlySet<NotifyParty> Of(IEnumerable<string> tokens)
    {
        HashSet<NotifyParty> parties = [];

        foreach (string token in tokens)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            if (Parties.TryGetValue(token.Trim(), out NotifyParty[]? mapped))
            {
                parties.UnionWith(mapped);
            }
        }

        return parties;
    }
}
