using Azure.Storage.Queues;
using Azure.Storage.Queues.Specialized;
using Files.Contracts;

namespace Files.Worker;

// A message that is not valid Base64 never reaches FileProcessor: the SDK cannot decode it. Without a
// handler, ReceiveMessagesAsync throws for the whole batch, every time the message reappears. With one,
// the SDK skips the message and calls the handler, which parks it in the poison queue.
public static class UndecodableMessages
{
    public static void MoveToPoison(QueueClientOptions options, IServiceProvider services)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(UndecodableMessages));

        // The worker only receives asynchronously, so the handler only uses async calls.
        options.MessageDecodingFailed += async args =>
        {
            if (args.ReceivedMessage is not { } message) return;

            var poison = args.Queue.GetParentQueueServiceClient().GetQueueClient(FileUploaded.PoisonQueueName);
            await poison.SendMessageAsync(message.Body, cancellationToken: args.CancellationToken);
            await args.Queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, args.CancellationToken);

            logger.LogError("Moved message {MessageId} to {PoisonQueue}: not valid Base64", message.MessageId, poison.Name);
        };
    }
}
