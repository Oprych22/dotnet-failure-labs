namespace Lab.Scenario;

/// The code each step ran, for the page's code view: paths inside the lab folder, lines first to last.
/// Tests/ScenarioTests checks every link stays inside its file; after moving code, check they still point at it.
public static class Links
{
    private const string Steps = "src/Scenario/Steps.cs";
    private const string Payment = "src/Payments/Program.cs#L16-L40";       // POST /payments: threshold, Fraud, fail closed
    private const string Reason = "src/Payments/FraudCheck.cs#L30-L41";     // each failure's reason
    private const string Capacity = "src/Payments/Capacity.cs#L14-L52";     // 10 at a time, no queue, 503 at the door
    private const string None = "src/Payments/Pipelines.cs#L36-L37";
    private const string Timeout = "src/Payments/Pipelines.cs#L39-L48";
    private const string Retry = "src/Payments/Pipelines.cs#L50-L78";
    private const string Breaker = "src/Payments/Pipelines.cs#L80-L91";
    private const string Standard = "src/Payments/Pipelines.cs#L93-L124";
    private const string Bulkhead = "src/Payments/Pipelines.cs#L126-L140";
    private const string BreakerSettings = "src/Payments/Pipelines.cs#L145-L162"; // ratio, throughput, break; shared
    private const string Check = "src/Fraud/Program.cs#L12-L30";            // counts every call, refuses on `fail`
    private const string Plans = "src/Gateway/Plans.cs#L6-L55";             // plans, a bucket per key, Retry-After
    private const string Limiter = "src/Gateway/Program.cs#L27-L55";        // key, token, 429 before YARP
    private const string WithToxic = $"{Steps}#L388-L422";                  // and Undo
    private const string WithFraudFault = $"{Steps}#L429-L441";
    private const string Until = $"{Steps}#L443-L476";
    private const string Look = $"{Steps}#L502-L534";                       // every read of what each part counted

    private static readonly Dictionary<string, string[]> ByStep = new()
    {
        ["healthy"] = [$"{Steps}#L142-L151", Payment, Timeout, Check, Look],
        ["no-timeout"] = [$"{Steps}#L153-L190", Capacity, Payment, None, Reason, WithToxic, Until, Look],
        ["timeout"] = [$"{Steps}#L192-L206", Payment, Timeout, Reason, WithToxic, Until, Look],
        ["retry"] = [$"{Steps}#L208-L222", WithFraudFault, Retry, Check, Payment, Look],
        ["breaker"] = [$"{Steps}#L224-L256", Breaker, BreakerSettings, Reason, Payment, WithFraudFault, Check, Look],
        ["retry-storm"] =
            [$"{Steps}#L258-L302", Retry, Standard, BreakerSettings, Reason, Payment, WithFraudFault, Check, Look],
        ["rate-limit"] = [$"{Steps}#L304-L336", Plans, Limiter, Payment],
        ["bulkhead"] = [$"{Steps}#L338-L348", Bulkhead, Reason, Payment, Capacity, WithToxic, Look],
        ["reset"] =
        [
            $"{Steps}#L350-L386", "src/Payments/Program.cs#L46-L55", "src/Fraud/Program.cs#L33-L38",
            "src/Gateway/Program.cs#L21-L25", Look,
        ],
    };

    public static IReadOnlyList<string> For(string step) => ByStep.GetValueOrDefault(step) ?? [];
}
