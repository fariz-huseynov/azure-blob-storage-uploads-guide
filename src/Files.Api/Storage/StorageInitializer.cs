using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using Microsoft.Extensions.Options;

namespace Files.Api.Storage;

// Hosted services start before Kestrel accepts requests, so the container and the
// queue exist before the first upload arrives.
public sealed class StorageInitializer(
    BlobContainerClient container,
    QueueClient queue,
    IOptions<StorageOptions> options,
    ILogger<StorageInitializer> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.CreateIfMissing) return;

        var response = await container.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
        if (response is not null)
        {
            logger.LogInformation("Created blob container {Container}", container.Name);
        }

        await queue.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
