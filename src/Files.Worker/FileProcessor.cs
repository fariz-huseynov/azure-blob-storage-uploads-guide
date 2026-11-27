using System.Security.Cryptography;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Files.Contracts;
using Microsoft.Extensions.Options;

namespace Files.Worker;

public sealed class FileProcessor(
    QueueClient queue,
    BlobServiceClient blobService,
    IOptions<WorkerOptions> options,
    TimeProvider time,
    ILogger<FileProcessor> logger) : BackgroundService
{
    // Up to 32 messages per call is the Queue Storage maximum.
    private const int BatchSize = 16;

    // A received message stays invisible to other readers for this long. If the worker
    // crashes before deleting it, the message reappears and is processed again.
    private static readonly TimeSpan VisibilityTimeout = TimeSpan.FromSeconds(30);

    private readonly BlobContainerClient _container =
        blobService.GetBlobContainerClient(options.Value.ContainerName);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await queue.CreateIfNotExistsAsync(cancellationToken: stoppingToken);
        logger.LogInformation("Listening on queue {Queue}", queue.Name);

        using var timer = new PeriodicTimer(options.Value.PollInterval, time);
        do
        {
            try
            {
                await DrainQueueAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Storage briefly unreachable: log and try again on the next tick.
                logger.LogError(ex, "Polling {Queue} failed", queue.Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task DrainQueueAsync(CancellationToken ct)
    {
        while (true)
        {
            QueueMessage[] messages = await queue.ReceiveMessagesAsync(BatchSize, VisibilityTimeout, ct);
            if (messages.Length == 0) return;

            foreach (var message in messages)
            {
                await HandleAsync(message, ct);
            }
        }
    }

    private async Task HandleAsync(QueueMessage message, CancellationToken ct)
    {
        try
        {
            var uploaded = message.Body.ToObjectFromJson<FileUploaded>()
                ?? throw new InvalidOperationException("Empty message body.");

            var sha256 = await ProcessAsync(uploaded, ct);
            await queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, ct);

            logger.LogInformation("Processed {BlobName}: sha256 {Sha256}", uploaded.BlobName, sha256);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Not deleted: the message becomes visible again after the visibility timeout.
            logger.LogWarning(ex, "Message {MessageId} failed (attempt {DequeueCount})",
                message.MessageId, message.DequeueCount);
        }
    }

    private async Task<string> ProcessAsync(FileUploaded uploaded, CancellationToken ct)
    {
        var blob = _container.GetBlobClient(uploaded.BlobName);

        // Stream the blob through the hash: memory use stays small whatever the file size.
        string sha256;
        await using (var stream = await blob.OpenReadAsync(cancellationToken: ct))
        {
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
        }

        // SetMetadata replaces all metadata, so start from what the blob already has.
        var properties = await blob.GetPropertiesAsync(cancellationToken: ct);
        var metadata = new Dictionary<string, string>(properties.Value.Metadata, StringComparer.OrdinalIgnoreCase)
        {
            [FileStatus.MetadataKey] = FileStatus.Processed,
            [FileStatus.Sha256MetadataKey] = sha256,
        };
        await blob.SetMetadataAsync(metadata, cancellationToken: ct);

        return sha256;
    }
}
