namespace Motee.Domain.Auth;

public enum OtpPurpose
{
    EmailVerification,
    PasswordReset,

    // Joining a second company with an account you already have.
    //
    // Its own purpose so a code cannot cross between flows: one mailed to confirm an
    // address must not add somebody to a company, and one mailed to join must not reset
    // a password. The codes are six digits and the mailbox is the same; only the purpose
    // keeps them apart.
    JoinCompany,
}
