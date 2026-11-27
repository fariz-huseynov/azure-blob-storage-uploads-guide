using Azure.Storage.Blobs;

namespace Files.Api.Files;

public static class FileEndpoints
{
    public static IEndpointRouteBuilder MapFileEndpoints(this IEndpointRouteBuilder app)
    {
        var files = app.MapGroup("/files");

        files.MapGet("/", ListFiles);

        return app;
    }

    private static async Task<IResult> ListFiles(BlobContainerClient container, CancellationToken ct)
    {
        var result = new List<FileSummary>();
        await foreach (var blob in container.GetBlobsAsync(cancellationToken: ct))
        {
            result.Add(new FileSummary(
                blob.Name,
                blob.Properties.ContentLength,
                blob.Properties.ContentType,
                blob.Properties.LastModified));
        }

        return TypedResults.Ok(result);
    }
}
