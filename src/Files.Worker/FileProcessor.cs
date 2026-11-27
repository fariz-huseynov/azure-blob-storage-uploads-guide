using System.Security.Cryptography;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using Files.Contracts;
using Microsoft.Extensions.Options;

namespace Files.Worker;

public sealed class FileProcessor(
    QueueServiceClient queueService,
    BlobServiceClient blobService,
    IOptions<WorkerOptions> options,
    TimeProvider time,
    ILogger<FileProcessor> logger) : BackgroundService
{
    // Up to 32 messages per call is the Queue Storage maximum.
    private const int BatchSize = 16;

    private readonly WorkerOptions _options = options.Value;
    private readonly QueueClient _queue = queueService.GetQueueClient(FileUploaded.QueueName);
    private readonly QueueClient _poisonQueue = queueService.GetQueueClient(FileUploaded.PoisonQueueName);
    private readonly BlobContainerClient _container = blobService.GetBlobContainerClient(options.Value.ContainerName);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.CreateQueuesIfMissing)
        {
            await _queue.CreateIfNotExistsAsync(cancellationToken: stoppingToken);
            await _poisonQueue.CreateIfNotExistsAsync(cancellationToken: stoppingToken);
        }

        logger.LogInformation("Listening on queue {Queue} (max {MaxAttempts} attempts, then {PoisonQueue})",
            _queue.Name, _options.MaxAttempts, _poisonQueue.Name);

        // Log health changes once, not on every failed poll, so an outage does not flood the logs.
        var healthy = true;
        using var timer = new PeriodicTimer(_options.PollInterval, time);
        do
        {
            try
            {
                await DrainQueueAsync(stoppingToken);
                if (!healthy)
                {
                    healthy = true;
                    logger.LogInformation("Worker healthy: queue {Queue} reachable again", _queue.Name);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The SDK has already retried with backoff; wait for the next tick and try again.
                if (healthy)
                {
                    healthy = false;
                    logger.LogError(ex, "Worker unhealthy: polling {Queue} failed, retrying every {PollInterval}",
                        _queue.Name, _options.PollInterval);
                }
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task DrainQueueAsync(CancellationToken ct)
    {
        while (true)
        {
            QueueMessage[] messages = await _queue.ReceiveMessagesAsync(BatchSize, _options.VisibilityTimeout, ct);
            if (messages.Length == 0) return;

            foreach (var message in messages)
            {
                await HandleAsync(message, ct);
            }
        }
    }

    private async Task HandleAsync(QueueMessage message, CancellationToken ct)
    {
        FileUploaded? uploaded;
        try
        {
            uploaded = message.Body.ToObjectFromJson<FileUploaded>();
        }
        catch (JsonException)
        {
            uploaded = null;
        }

        if (uploaded is null)
        {
            // Retrying cannot fix a message we cannot read.
            await MoveToPoisonAsync(message, "unreadable message body", ct);
            return;
        }

        try
        {
            var outcome = await ProcessAsync(uploaded, ct);
            await _queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, ct);
            logger.LogInformation("{Outcome} {BlobName}", outcome, uploaded.BlobName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Storage errors carry a status and code (e.g. "404 BlobNotFound"); HEAD requests have no message body.
            var error = ex is RequestFailedException storage ? $"{storage.Status} {storage.ErrorCode}" : ex.Message;

            if (message.DequeueCount >= _options.MaxAttempts)
            {
                await MoveToPoisonAsync(message, error, ct);
                return;
            }

            // Not deleted: the message becomes visible again after the visibility timeout.
            logger.LogWarning("Attempt {DequeueCount}/{MaxAttempts} for {BlobName} failed: {Error}",
                message.DequeueCount, _options.MaxAttempts, uploaded.BlobName, error);
        }
    }

    private async Task<string> ProcessAsync(FileUploaded uploaded, CancellationToken ct)
    {
        var blob = _container.GetBlobClient(uploaded.BlobName);
        var properties = (await blob.GetPropertiesAsync(cancellationToken: ct)).Value;

        // At-least-once delivery means the same message can arrive twice: the second time is a no-op.
        if (properties.Metadata.TryGetValue(FileStatus.MetadataKey, out var status) && status == FileStatus.Processed)
        {
            return "Already processed";
        }

        // Stream the blob through the hash: memory use stays small whatever the file size.
        string sha256;
        // Read exactly the version whose properties we just fetched.
        var readOptions = new BlobOpenReadOptions(allowModifications: false)
        {
            Conditions = new BlobRequestConditions { IfMatch = properties.ETag },
        };
        await using (var stream = await blob.OpenReadAsync(readOptions, ct))
        {
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
        }

        // SetMetadata replaces all metadata, so start from what the blob already has.
        var metadata = new Dictionary<string, string>(properties.Metadata, StringComparer.OrdinalIgnoreCase)
        {
            [FileStatus.MetadataKey] = FileStatus.Processed,
            [FileStatus.Sha256MetadataKey] = sha256,
        };
        // Only if the blob is still the version we hashed. If it changed meanwhile, storage answers
        // 412, the message is retried, and the next attempt hashes the new content.
        await blob.SetMetadataAsync(metadata, new BlobRequestConditions { IfMatch = properties.ETag }, ct);

        return $"Processed (sha256 {sha256})";
    }

    private async Task MoveToPoisonAsync(QueueMessage message, string reason, CancellationToken ct)
    {
        // Send first, then delete: a crash in between leaves a duplicate, never a lost message.
        await _poisonQueue.SendMessageAsync(message.Body, cancellationToken: ct);
        await _queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, ct);

        logger.LogError("Moved message {MessageId} to {PoisonQueue} after {DequeueCount} attempt(s): {Reason}",
            message.MessageId, _poisonQueue.Name, message.DequeueCount, reason);
    }
}
