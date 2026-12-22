using Amazon.SQS.Model;
using Lab.Common;

namespace Lab.Tests;

/// What ElasticMQ does that the lab's page relies on. If one fails, ElasticMQ differs from SQS: say so in README.
public class QueueFacts
{

    [Fact]
    public async Task Redrive_moves_a_message_to_the_dlq_after_three_receives()
    {
        var sqs = Sqs.Client(TestQueues.Url);
        var (main, dlq) = await TestQueues.New("redrive");
        await sqs.SendMessageAsync(main, "hello");
        for (var i = 0; i < 3; i++)
        {
            var got = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = main, WaitTimeSeconds = 1 });
            var m = Assert.Single(got.Messages!);
            await sqs.ChangeMessageVisibilityAsync(main, m.ReceiptHandle, 0);
        }
        // Three receives are the limit, not yet the move: the message is still on main (as in SQS) until the next
        // receive attempt, which finds nothing because the message goes to the DLQ instead of being handed out.
        Assert.Equal(1, await Count(sqs, main, "ApproximateNumberOfMessages"));
        var fourth = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = main, WaitTimeSeconds = 1 });
        Assert.Empty(fourth.Messages!);
        Assert.Equal(0, await Count(sqs, main, "ApproximateNumberOfMessages") +
                        await Count(sqs, main, "ApproximateNumberOfMessagesNotVisible"));
        Assert.Equal(1, await Count(sqs, dlq, "ApproximateNumberOfMessages"));
    }

    [Fact]
    public async Task Redrive_happens_on_the_next_receive_not_in_the_background()
    {
        var sqs = Sqs.Client(TestQueues.Url);
        var (main, dlq) = await TestQueues.New("lazy");
        await sqs.SendMessageAsync(main, "hello");
        for (var i = 0; i < 3; i++)
        {
            var got = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = main, WaitTimeSeconds = 1 });
            await sqs.ChangeMessageVisibilityAsync(main, Assert.Single(got.Messages!).ReceiptHandle, 0);
        }
        await Task.Delay(2000);
        Assert.Equal(0, await Count(sqs, dlq, "ApproximateNumberOfMessages"));
    }

    [Fact]
    public async Task ApproximateReceiveCount_counts_receives()
    {
        var sqs = Sqs.Client(TestQueues.Url);
        var (main, _) = await TestQueues.New("count");
        await sqs.SendMessageAsync(main, "hello");
        for (var expected = 1; expected <= 3; expected++)
        {
            var got = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest
            {
                QueueUrl = main, WaitTimeSeconds = 1, MessageSystemAttributeNames = ["ApproximateReceiveCount"],
            });
            var m = Assert.Single(got.Messages!);
            Assert.Equal(expected.ToString(), m.Attributes!["ApproximateReceiveCount"]);
            await sqs.ChangeMessageVisibilityAsync(main, m.ReceiptHandle, 0);
        }
    }

    [Fact]
    public async Task Message_attributes_round_trip()
    {
        var sqs = Sqs.Client(TestQueues.Url);
        var (main, _) = await TestQueues.New("attrs");
        const string tp = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        await sqs.SendMessageAsync(new SendMessageRequest
        {
            QueueUrl = main, MessageBody = "hello",
            MessageAttributes = new() { ["traceparent"] = new MessageAttributeValue { DataType = "String", StringValue = tp } },
        });
        var got = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest
        {
            QueueUrl = main, WaitTimeSeconds = 1, MessageAttributeNames = ["traceparent"],
        });
        var m = Assert.Single(got.Messages!);
        Assert.Equal(tp, m.MessageAttributes!["traceparent"].StringValue);
    }

    [Fact]
    public async Task Purge_empties_visible_and_in_flight()
    {
        var sqs = Sqs.Client(TestQueues.Url);
        var (main, _) = await TestQueues.New("purge");
        await sqs.SendMessageAsync(main, "one");
        await sqs.SendMessageAsync(main, "two");
        // One message goes in flight (received, not deleted), one stays visible.
        await sqs.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = main, WaitTimeSeconds = 1, MaxNumberOfMessages = 1 });
        Assert.Equal(1, await Count(sqs, main, "ApproximateNumberOfMessagesNotVisible"));
        await sqs.PurgeQueueAsync(new PurgeQueueRequest { QueueUrl = main });
        Assert.Equal(0, await Count(sqs, main, "ApproximateNumberOfMessages"));
        Assert.Equal(0, await Count(sqs, main, "ApproximateNumberOfMessagesNotVisible"));
    }

    static async Task<int> Count(Amazon.SQS.IAmazonSQS sqs, string url, string name)
    {
        var a = await sqs.GetQueueAttributesAsync(url, [name]);
        return int.Parse(a.Attributes![name]);
    }
}
