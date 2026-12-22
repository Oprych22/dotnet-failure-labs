using Amazon.SQS.Model;
using Lab.Common;

namespace Lab.Tests;

public static class TestQueues
{
    public static string Url => Environment.GetEnvironmentVariable("TEST_SQS")
        ?? throw new InvalidOperationException("TEST_SQS is not set: run outbox/test.sh");

    /// A queue and its dead-letter queue, with the lab's settings: 5 s visibility (or `visibilitySeconds`), moved on after 3 receives.
    public static async Task<(string Main, string Dlq)> New(string prefix, int visibilitySeconds = 5)
    {
        var sqs = Sqs.Client(Url);
        var id = Guid.NewGuid().ToString("N")[..8];
        var dlq = (await sqs.CreateQueueAsync($"{prefix}-{id}-dlq")).QueueUrl;
        var dlqArn = (await sqs.GetQueueAttributesAsync(dlq, ["QueueArn"])).Attributes!["QueueArn"];
        var main = (await sqs.CreateQueueAsync(new CreateQueueRequest
        {
            QueueName = $"{prefix}-{id}",
            Attributes = new()
            {
                ["VisibilityTimeout"] = visibilitySeconds.ToString(),
                ["RedrivePolicy"] = $$"""{"deadLetterTargetArn":"{{dlqArn}}","maxReceiveCount":"3"}""",
            },
        })).QueueUrl;
        return (main, dlq);
    }
}
