using Azure.Storage.Blobs;
using Azure.Storage.Sas;
using Files.Api.Files;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;

namespace Files.Api.UploadUrls;

public static class UploadUrlEndpoint
{
    public static Results<Ok<UploadUrlResponse>, ProblemHttpResult> CreateUploadUrl(
        UploadUrlRequest request,
        BlobContainerClient container,
        IOptions<UploadOptions> uploads,
        IOptions<SasOptions> sasOptions,
        TimeProvider time)
    {
        if (string.IsNullOrWhiteSpace(request.FileName))
        {
            return FileEndpoints.Problem(StatusCodes.Status400BadRequest, "Missing file name", "Send a fileName.");
        }

        if (uploads.Value.AllowedMediaType(request.ContentType) is not { } contentType)
        {
            return FileEndpoints.UnsupportedType(uploads.Value);
        }

        var id = Guid.CreateVersion7();
        var blob = container.GetBlobClient(BlobNames.Create(id, request.FileName));

        // Signing a service SAS needs the account key, which only a key-based client has.
        if (!blob.CanGenerateSasUri)
        {
            return FileEndpoints.Problem(StatusCodes.Status500InternalServerError, "Upload URLs unavailable",
                "The storage client cannot sign SAS URLs.");
        }

        var sas = sasOptions.Value;
        var now = time.GetUtcNow();
        var expiresOn = now + sas.ValidFor;

        // Least privilege: create and write this one blob, nothing else, for a few minutes.
        var builder = new BlobSasBuilder(BlobSasPermissions.Create | BlobSasPermissions.Write, expiresOn)
        {
            BlobContainerName = container.Name,
            BlobName = blob.Name,
            Resource = "b",
            StartsOn = now - sas.ClockSkew,
            Protocol = blob.Uri.Scheme == Uri.UriSchemeHttps ? SasProtocol.Https : SasProtocol.HttpsAndHttp,
        };

        var headers = new Dictionary<string, string>
        {
            ["x-ms-blob-type"] = "BlockBlob",
            ["x-ms-blob-content-type"] = contentType,
            [$"x-ms-meta-{FileMetadata.OriginalName}"] = FileMetadata.EncodeName(request.FileName),
            // Create only: a second PUT with the same URL gets 409 instead of replacing the file.
            ["If-None-Match"] = "*",
        };

        return TypedResults.Ok(new UploadUrlResponse(id, blob.GenerateSasUri(builder), expiresOn, headers));
    }
}
