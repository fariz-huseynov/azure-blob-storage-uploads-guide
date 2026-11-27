using Azure.Storage.Blobs;
using Azure.Storage.Sas;
using Files.Api.Files;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;

namespace Files.Api.UploadUrls;

public static class UploadUrlEndpoint
{
    public static async Task<Results<Ok<UploadUrlResponse>, ProblemHttpResult>> CreateUploadUrl(
        UploadUrlRequest request,
        BlobServiceClient blobService,
        BlobContainerClient container,
        IOptions<UploadOptions> uploads,
        IOptions<SasOptions> sasOptions,
        TimeProvider time,
        CancellationToken ct)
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

        var sas = sasOptions.Value;
        var now = time.GetUtcNow();
        var startsOn = now - sas.ClockSkew;
        var expiresOn = now + sas.ValidFor;

        // Least privilege: create and write this one blob, nothing else, for a few minutes.
        var builder = new BlobSasBuilder(BlobSasPermissions.Create | BlobSasPermissions.Write, expiresOn)
        {
            BlobContainerName = container.Name,
            BlobName = blob.Name,
            Resource = "b",
            StartsOn = startsOn,
            Protocol = blob.Uri.Scheme == Uri.UriSchemeHttps ? SasProtocol.Https : SasProtocol.HttpsAndHttp,
        };

        Uri uploadUrl;
        if (blob.CanGenerateSasUri)
        {
            // Key-based client (Azurite): a service SAS signed with the account key.
            uploadUrl = blob.GenerateSasUri(builder);
        }
        else
        {
            // Entra ID client (Azure): ask storage for a user delegation key, valid only for this
            // SAS's lifetime, and sign with it. Needs generateUserDelegationKey, which
            // Storage Blob Data Contributor includes.
            var key = await blobService.GetUserDelegationKeyAsync(startsOn, expiresOn, ct);
            uploadUrl = new BlobUriBuilder(blob.Uri)
            {
                Sas = builder.ToSasQueryParameters(key.Value, blobService.AccountName),
            }.ToUri();
        }

        var headers = new Dictionary<string, string>
        {
            ["x-ms-blob-type"] = "BlockBlob",
            ["x-ms-blob-content-type"] = contentType,
            [$"x-ms-meta-{FileMetadata.OriginalName}"] = FileMetadata.EncodeName(request.FileName),
            // Create only: a second PUT with the same URL gets 409 instead of replacing the file.
            ["If-None-Match"] = "*",
        };

        return TypedResults.Ok(new UploadUrlResponse(id, uploadUrl, expiresOn, headers));
    }
}
