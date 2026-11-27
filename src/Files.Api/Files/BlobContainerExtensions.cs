using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace Files.Api.Files;

public static class BlobContainerExtensions
{
    // The id is the first segment of the blob name, so one prefix listing finds the blob
    // and returns its properties and metadata in the same call.
    public static async Task<BlobItem?> FindFileAsync(this BlobContainerClient container, Guid id, CancellationToken ct)
    {
        var options = new GetBlobsOptions { Prefix = BlobNames.Prefix(id), Traits = BlobTraits.Metadata };
        await foreach (var blob in container.GetBlobsAsync(options, ct))
        {
            return blob;
        }

        return null;
    }
}
