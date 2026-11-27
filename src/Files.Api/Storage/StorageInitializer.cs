using Azure.Storage.Blobs;

namespace Files.Api.Storage;

// Hosted services start before Kestrel accepts requests, so the container
// exists before the first upload arrives.
public sealed class StorageInitializer(BlobContainerClient container, ILogger<StorageInitializer> logger)
    : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var response = await container.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
        if (response is not null)
        {
            logger.LogInformation("Created blob container {Container}", container.Name);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
