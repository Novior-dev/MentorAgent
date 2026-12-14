namespace Novior.MentorAgent.Abstractions.Models;

/// <summary>
/// What the gate would decide about one action, in a <see cref="MentorGateEntry"/>: the decision a call with no
/// arguments of its own would get on the surface and for the user of the <see cref="MentorGateQuery"/>. The value of
/// <see cref="MentorGateEntry.ReasonCode"/> is one of the constants of <see cref="MentorActionReasons"/>.
/// </summary>
public enum MentorGateOutcome
{
    /// <summary>Offered, and a call runs: <see cref="MentorActionReasons.Allowed"/>.</summary>
    Allowed = 0,

    /// <summary>Offered, and a call asks the user to confirm it before it runs: <see cref="MentorActionReasons.Operator"/>.</summary>
    ConfirmationRequested = 1,

    /// <summary>
    /// Refused: off (<see cref="MentorActionReasons.Disabled"/>), for the roles
    /// (<see cref="MentorActionReasons.RoleMissing"/>, <see cref="MentorActionReasons.LoginRequired"/>,
    /// <see cref="MentorActionReasons.AuthNotConfigured"/>) or by a policy (<see cref="MentorActionReasons.NotAuthorized"/>),
    /// and then not offered; or offered, and a call that asks for a confirmation nobody can give is refused
    /// (<see cref="MentorActionReasons.NobodyToConfirm"/>).
    /// </summary>
    Denied = 2,

    /// <summary>
    /// The governor (<see cref="MentorActionReasons.GovernorFailed"/>) or a policy
    /// (<see cref="MentorActionReasons.PolicyException"/>, <see cref="MentorActionReasons.PolicyTimeout"/>) failed, and
    /// the action is not offered.
    /// </summary>
    PolicyFailed = 3,
}
