namespace Lab.Scenario;

/// The code each step ran, for the page's code view: paths inside the lab folder, lines first to last.
/// Tests/ScenarioTests checks every link stays inside its file; after moving code, check they still point at it.
public static class Links
{
    private const string Steps = "src/Scenario/Steps.cs";
    private const string Payments = "src/Api/Program.cs#L22-L83";      // POST /payments: key, transaction, answer
    private const string Hold = "src/Api/Program.cs#L46-L52";          // holdBeforeCommit, after the key is stored
    private const string Claim = "src/Api/Idempotency.cs#L27-L72";     // the key: new, replay, in progress, mismatch
    private const string OneTransaction = "src/Api/Payments.cs#L92-L130"; // payment, outbox row, key: one commit
    private const string Relay = "src/Relay/OutboxRelay.cs";
    private const string Sender = "src/Sender/BankAdapter.cs";
    private const string HandleOne = $"{Sender}#L50-L103";              // receive, inbox check, bank call, delete
    private const string CallBank = $"{Sender}#L121-L161";              // the key header, the 2 s timeout
    private const string Inbox = "src/Sender/Inbox.cs#L42-L56";
    private const string Bank = "src/Bank/Program.cs#L17-L41";
    private const string BankKey = "src/Bank/Transfers.cs#L41-L67";     // insert, or the first transfer for the key
    private const string Until = $"{Steps}#L432-L450";
    private const string UntilDeliveries = $"{Steps}#L457-L465";
    private const string UntilQueuesEmpty = $"{Steps}#L469-L480";
    private const string Look = $"{Steps}#L538-L562";
    private const string DeadUrl = "src/Common/Sqs.cs#L11-L12";        // nothing listens: connection refused
    private const string Canonical = "src/Api/Payments.cs#L19-L22";    // the body the key's hash is taken of

    private static readonly Dictionary<string, string[]> ByStep = new()
    {
        ["dual-write"] = [$"{Steps}#L115-L128", "src/Api/DualWrite.cs#L10-L34", DeadUrl, Look],
        ["outbox"] =
        [
            $"{Steps}#L130-L148", Payments, OneTransaction, $"{Relay}#L40-L96", HandleOne, CallBank, Bank,
            UntilDeliveries, Look,
        ],
        ["queue-down"] = [$"{Steps}#L150-L184", $"{Relay}#L98-L145", DeadUrl, $"{Relay}#L40-L96", Until],
        ["client-retry"] = [$"{Steps}#L186-L217", Payments, Canonical, Claim, OneTransaction],
        ["racing-retries"] =
        [
            $"{Steps}#L219-L257", Hold, Claim, "src/Api/Program.cs#L38-L40", "src/Api/LabRoutes.cs#L40-L48", Until,
        ],
        ["relay-dies"] = [$"{Steps}#L259-L282", $"{Relay}#L40-L96", HandleOne, Inbox, UntilDeliveries],
        ["bank-slow-no-key"] = [$"{Steps}#L284-L324", HandleOne, CallBank, Bank, BankKey, Until],
        ["bank-slow"] = [$"{Steps}#L284-L324", HandleOne, CallBank, Bank, BankKey, Until],
        ["poison"] = [$"{Steps}#L326-L344", "src/Bank/Program.cs#L19-L24", HandleOne, UntilQueuesEmpty, Look],
        ["reset"] =
        [
            $"{Steps}#L346-L405", "src/Api/LabRoutes.cs#L50-L55", "src/Sender/Program.cs#L31-L36",
            "src/Bank/Program.cs#L46-L51",
        ],
    };

    public static IReadOnlyList<string> For(string step) => ByStep.GetValueOrDefault(step) ?? [];
}
