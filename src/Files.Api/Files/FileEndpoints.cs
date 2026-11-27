using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Queues;
using Files.Api.UploadUrls;
using Files.Contracts;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Files.Api.Files;

public static class FileEndpoints
{
    public static IEndpointRouteBuilder MapFileEndpoints(this IEndpointRouteBuilder app)
    {
        var files = app.MapGroup("/files");

        files.MapGet("/", ListFiles);

        // A token-less API called by scripts and other services: no cookies, so no
        // cross-site request forgery risk. Keep antiforgery on if a browser form
        // posts here with cookie authentication.
        files.MapPost("/", UploadFile).DisableAntiforgery();

        files.MapPost("/upload-url", UploadUrlEndpoint.CreateUploadUrl);

        files.MapGet("/{id:guid}", DownloadFile);
        files.MapDelete("/{id:guid}", DeleteFile);

        return app;
    }

    private static async Task<Ok<List<FileSummary>>> ListFiles(BlobContainerClient container, CancellationToken ct)
    {
        var result = new List<FileSummary>();
        await foreach (var blob in container.GetBlobsAsync(new GetBlobsOptions { Traits = BlobTraits.Metadata }, ct))
        {
            if (!BlobNames.TryGetId(blob.Name, out var id)) continue;

            result.Add(new FileSummary(
                id,
                FileMetadata.DecodeName(blob.Metadata) ?? Path.GetFileName(blob.Name),
                blob.Properties.ContentLength,
                blob.Properties.ContentType,
                blob.Properties.LastModified,
                FileMetadata.Get(blob.Metadata, FileStatus.MetadataKey) ?? FileStatus.Pending,
                FileMetadata.Get(blob.Metadata, FileStatus.Sha256MetadataKey)));
        }

        return TypedResults.Ok(result);
    }

    private static async Task<Results<Created<FileSummary>, ProblemHttpResult>> UploadFile(
        IFormFile file,
        BlobContainerClient container,
        QueueClient queue,
        IOptions<UploadOptions> options,
        TimeProvider time,
        ILoggerFactory loggerFactory,
        HttpResponse response,
        CancellationToken ct)
    {
        var limits = options.Value;

        if (file.Length == 0)
        {
            return Problem(StatusCodes.Status400BadRequest, "Empty file", "The uploaded file has no content.");
        }

        if (file.Length > limits.MaxBytes)
        {
            return Problem(StatusCodes.Status413PayloadTooLarge, "File too large",
                $"The file is {file.Length} bytes; the limit is {limits.MaxBytes} bytes.");
        }

        if (limits.AllowedMediaType(file.ContentType) is not { } contentType)
        {
            return UnsupportedType(limits);
        }

        var id = Guid.CreateVersion7();
        var blob = container.GetBlobClient(BlobNames.Create(id, file.FileName));

        BlobContentInfo info;
        try
        {
            await using var stream = file.OpenReadStream();
            info = await blob.UploadAsync(stream, new BlobUploadOptions
            {
                HttpHeaders = new BlobHttpHeaders { ContentType = contentType },
                Metadata = new Dictionary<string, string>
                {
                    [FileMetadata.OriginalName] = FileMetadata.EncodeName(file.FileName),
                    [FileStatus.MetadataKey] = FileStatus.Pending,
                },
                // "Only if no blob has this name": storage checks it atomically, so two writers
                // can never silently replace each other's file.
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
            }, ct);
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.BlobAlreadyExists)
        {
            return Problem(StatusCodes.Status409Conflict, "File already exists", "A file with this id already exists.");
        }

        // The blob is stored first, then announced. If sending fails the client gets a 500
        // and the file stays "pending"; the reverse order could announce a file that never arrived.
        var message = new FileUploaded(id, blob.Name, time.GetUtcNow());
        await queue.SendMessageAsync(BinaryData.FromObjectAsJson(message), cancellationToken: ct);

        loggerFactory.CreateLogger(typeof(FileEndpoints))
            .LogInformation("Uploaded {BlobName} ({Size} bytes, {ContentType})", blob.Name, file.Length, contentType);

        // The client can send this back in If-Match to delete exactly this version.
        response.Headers.ETag = info.ETag.ToString("H");

        var summary = new FileSummary(
            id, Path.GetFileName(file.FileName), file.Length, contentType, info.LastModified, FileStatus.Pending, null);
        return TypedResults.Created($"/files/{id}", summary);
    }

    private static async Task<Results<FileStreamHttpResult, NotFound>> DownloadFile(
        Guid id, BlobContainerClient container, CancellationToken ct)
    {
        var item = await container.FindFileAsync(id, ct);
        if (item is null) return TypedResults.NotFound();

        Stream content;
        try
        {
            // A seekable stream that fetches the blob in chunks as it is read. With
            // allowModifications: false it fails instead of mixing two versions of the blob.
            content = await container.GetBlobClient(item.Name)
                .OpenReadAsync(new BlobOpenReadOptions(allowModifications: false), ct);
        }
        catch (RequestFailedException ex) when (ex.Status == StatusCodes.Status404NotFound)
        {
            // Deleted between the lookup and the read.
            return TypedResults.NotFound();
        }

        return TypedResults.Stream(
            content,
            contentType: item.Properties.ContentType ?? "application/octet-stream",
            fileDownloadName: FileMetadata.DecodeName(item.Metadata) ?? Path.GetFileName(item.Name),
            lastModified: item.Properties.LastModified,
            entityTag: item.Properties.ETag is { } etag ? new EntityTagHeaderValue(etag.ToString("H")) : null,
            enableRangeProcessing: true);
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> DeleteFile(
        Guid id,
        [FromHeader(Name = "If-Match")] string? ifMatch,
        BlobContainerClient container,
        CancellationToken ct)
    {
        var item = await container.FindFileAsync(id, ct);
        if (item is null) return TypedResults.NotFound();

        // With If-Match, storage deletes the blob only if it is still the version the client saw.
        var conditions = ifMatch is null ? null : new BlobRequestConditions { IfMatch = new ETag(ifMatch) };

        try
        {
            var deleted = await container.GetBlobClient(item.Name)
                .DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, conditions, ct);

            return deleted.Value ? TypedResults.NoContent() : TypedResults.NotFound();
        }
        catch (RequestFailedException ex) when (ex.Status == StatusCodes.Status412PreconditionFailed)
        {
            return Problem(StatusCodes.Status412PreconditionFailed, "File changed",
                "The file was modified after you read it. Get it again and retry with the new ETag.");
        }
    }

    internal static ProblemHttpResult UnsupportedType(UploadOptions limits) =>
        Problem(StatusCodes.Status415UnsupportedMediaType, "Unsupported file type",
            $"Allowed types: {string.Join(", ", limits.AllowedContentTypes)}.");

    internal static ProblemHttpResult Problem(int status, string title, string detail) =>
        TypedResults.Problem(statusCode: status, title: title, detail: detail);
}
