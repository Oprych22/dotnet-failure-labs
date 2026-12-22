namespace Lab.Scenario;

/// The code each step ran, for the page's code view: paths inside the lab folder, lines first to last.
/// Tests/ScenarioTests checks every link stays inside its file; after moving code, check they still point at it.
public static class Links
{
    private const string Steps = "src/Scenario/Steps.cs";
    private const string Approvals = "src/Approvals/Program.cs";
    private const string Rules = "src/Approvals/Rules.cs";
    private const string Bff = "src/Bff";

    private static readonly Dictionary<string, string[]> ByStep = new()
    {
        ["sign-in"] = [$"{Steps}#L143-L157", $"{Steps}#L493-L506"],
        ["junk-at-the-door"] =
        [
            $"{Steps}#L159-L186", $"{Steps}#L589-L596", "src/Common/Jwt.cs#L16-L27",
            "src/Common/Rejections.cs#L21-L28", "src/Gateway/Routes.cs#L21-L27",
        ],
        ["sam-creates"] = [$"{Steps}#L188-L197", "src/Payments/Program.cs#L17-L36"],
        ["sam-approves-own"] = [$"{Rules}#L25-L27", $"{Approvals}#L71-L74", $"{Steps}#L199-L208"],
        ["priya-over-limit"] =
            [$"{Rules}#L29-L31", "src/Approvals/Store.cs#L32-L39", $"{Approvals}#L69-L74", $"{Steps}#L210-L219"],
        ["ana-other-company"] = [$"{Rules}#L21-L23", $"{Approvals}#L47-L51", $"{Steps}#L221-L228"],
        ["priya-approves"] =
        [
            $"{Rules}#L15-L38", $"{Approvals}#L76-L119", "src/Approvals/ClientToken.cs#L18-L40",
            "src/Approvals/Clients.cs#L44-L57", "src/Ledger/Program.cs#L17-L62", $"{Steps}#L230-L242",
        ],
        ["ledger-direct"] =
        [
            "src/Ledger/Program.cs#L7-L7", "src/Ledger/Program.cs#L19-L27", "src/Common/Jwt.cs#L23-L25",
            $"{Steps}#L244-L261",
        ],
        ["remove-priya"] =
        [
            $"{Steps}#L263-L297", $"{Approvals}#L135-L142", "src/Approvals/CurrentGroups.cs#L11-L24",
            $"{Approvals}#L76-L88", $"{Rules}#L33-L35", $"{Steps}#L508-L517",
        ],
        ["bff-sign-in"] =
        [
            $"{Steps}#L301-L329", $"{Steps}#L622-L647", $"{Bff}/SignIn.cs#L19-L46", $"{Bff}/Pkce.cs#L1-L15",
            $"{Bff}/SignIn.cs#L48-L103", $"{Bff}/Api.cs#L42-L81",
        ],
        ["bff-refresh"] = [$"{Steps}#L331-L352", $"{Bff}/LabRoutes.cs#L9-L18", $"{Bff}/Api.cs#L83-L126"],
        ["refresh-reuse"] = [$"{Steps}#L354-L388", $"{Bff}/Api.cs#L104-L112"],
        ["bff-approves"] =
        [
            $"{Steps}#L390-L416", $"{Approvals}#L95-L101", "src/Approvals/TokenExchange.cs#L15-L44",
            "src/Approvals/Clients.cs#L44-L61", "src/Ledger/Program.cs#L32-L53",
        ],
        ["bff-sign-out"] = [$"{Steps}#L418-L457", $"{Bff}/SignOut.cs#L11-L54"],
        ["reset"] = [$"{Steps}#L459-L489", $"{Steps}#L578-L587", $"{Steps}#L598-L609", $"{Steps}#L660-L665"],
    };

    public static IReadOnlyList<string> For(string step) => ByStep.GetValueOrDefault(step) ?? [];
}
