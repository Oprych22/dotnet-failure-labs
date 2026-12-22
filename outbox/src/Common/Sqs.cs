using Amazon.Runtime;
using Amazon.SQS;

namespace Lab.Common;

public static class Sqs
{
    /// Config key `Sqs:Url`; this is its default.
    public const string DefaultUrl = "http://elasticmq:9324";

    /// Nothing listens here: connecting is refused at once. `publishFails` and `queueDown` point the client at it.
    public const string DeadUrl = "http://elasticmq:1";

    /// A client for ElasticMQ. The credentials are dummies (x / x): ElasticMQ does not check them. Timeouts are short so
    /// a dead queue shows up as a failure, not a hang.
    public static IAmazonSQS Client(string serviceUrl, int maxErrorRetry = 3) =>
        new AmazonSQSClient(new BasicAWSCredentials("x", "x"), new AmazonSQSConfig
        {
            ServiceURL = serviceUrl,
            AuthenticationRegion = "eu-west-2",
            MaxErrorRetry = maxErrorRetry,
            Timeout = TimeSpan.FromSeconds(3),
        });
}
