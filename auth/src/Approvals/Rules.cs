namespace Lab.Approvals;

/// Who is asking, as the token says: their id (sub), their company (org) and the groups in the token.
public record Caller(string Sub, string Org, IReadOnlyList<string> GroupsInToken);

/// The payment as Payments has it.
public record Payment(Guid Id, string Org, string CreatedBy, decimal Amount);

public record Decision(bool Allowed, string Reason);

/// The approval rules, and nothing else: no network, no database, no clock. Everything they need is passed in,
/// so each rule can be read and tested on its own. The first rule that fails gives the reason.
public static class Rules
{
    public static Decision MayApprove(Caller caller, Payment payment, decimal? limit, bool approverNow)
    {
        // 1. The token says what the caller was when they signed in.
        if (!caller.GroupsInToken.Contains("approver"))
            return No("not an approver (token)");

        // 2. Only payments of the caller's own company.
        if (payment.Org != caller.Org)
            return No("payment belongs to another company");

        // 3. Four eyes: whoever created a payment may not approve it.
        if (payment.CreatedBy == caller.Sub)
            return No("four eyes: you created it");

        // 4. The limit lives in Approvals' own table, not in the token. No row means nothing may be approved.
        if (limit is null || payment.Amount > limit)
            return No("over your approval limit");

        // 5. Keycloak, asked now (CurrentGroups): the token may be up to 5 minutes old.
        if (!approverNow)
            return No("no longer an approver (checked now)");

        return new Decision(true, "approver, same company, not the creator, within the limit, still an approver");
    }

    private static Decision No(string reason) => new(false, reason);
}
