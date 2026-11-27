# Step 04 — Download and delete files

**What you'll do:** stream blobs back to the client on `GET /files/{id}` with range requests, `ETag` and `Last-Modified`, and delete them on `DELETE /files/{id}`.

## Steps

1. Find a blob by its id with one prefix listing, in
   [BlobContainerExtensions.cs](../../src/Files.Api/Files/BlobContainerExtensions.cs).

   ```csharp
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
   ```

2. Map the two routes in [FileEndpoints.cs](../../src/Files.Api/Files/FileEndpoints.cs).
   The `:guid` constraint answers 404 for anything that is not a GUID.

   ```csharp
   files.MapGet("/{id:guid}", DownloadFile);
   files.MapDelete("/{id:guid}", DeleteFile);
   ```

3. Stream the download.

   ```csharp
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
   ```

4. Delete the blob.

   ```csharp
   private static async Task<Results<NoContent, NotFound>> DeleteFile(
       Guid id, BlobContainerClient container, CancellationToken ct)
   {
       var item = await container.FindFileAsync(id, ct);
       if (item is null) return TypedResults.NotFound();

       var deleted = await container.GetBlobClient(item.Name)
           .DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: ct);

       return deleted.Value ? TypedResults.NoContent() : TypedResults.NotFound();
   }
   ```

## Check it works

Start Azurite and the API, upload a file as in step 03, and copy its `id`.

```bash
curl -o out.pdf http://localhost:5080/files/<id>
cmp out.pdf sample.pdf && echo identical
```

The headers show what the browser gets:

```bash
curl -s -D - -o /dev/null http://localhost:5080/files/<id>
```

```text
HTTP/1.1 200 OK
Content-Length: 446
Content-Type: application/pdf
Accept-Ranges: bytes
ETag: "0x24AE6FFD2946700"
Last-Modified: Fri, 27 Nov 2026 09:09:37 GMT
Content-Disposition: attachment; filename="Invoice M_rz 2026.pdf"; filename*=UTF-8''Invoice%20M%C3%A4rz%202026.pdf
```

Ask for the first 8 bytes only:

```bash
curl -i -r 0-7 http://localhost:5080/files/<id>
```

```text
HTTP/1.1 206 Partial Content
Content-Length: 8
Content-Range: bytes 0-7/446

%PDF-1.4
```

Send the ETag back, as a browser cache does:

```bash
curl -i -H 'If-None-Match: "0x24AE6FFD2946700"' http://localhost:5080/files/<id>
```

```text
HTTP/1.1 304 Not Modified
ETag: "0x24AE6FFD2946700"
```

Delete it, then try again:

| Request | Status |
|---|---|
| `curl -i -X DELETE http://localhost:5080/files/<id>` | 204 No Content |
| The same request again | 404 Not Found (ProblemDetails) |
| `curl -i http://localhost:5080/files/00000000-0000-0000-0000-000000000001` | 404 Not Found |

## Why it works

**Streaming instead of buffering.** `DownloadContentAsync` would load the whole blob into memory
before sending a byte. `OpenReadAsync` returns a stream that downloads the blob in chunks (4 MB by
default) as ASP.NET Core reads it, so memory use stays flat whatever the file size. The stream is
also **seekable**: it knows the blob's length and can jump to any position.

**Range requests.** A client can ask for part of a file with a `Range: bytes=0-7` header; the
server answers `206 Partial Content` with a `Content-Range` header. Browsers use this to resume
broken downloads and video players use it to seek. `enableRangeProcessing: true` makes
`TypedResults.Stream` handle it: it seeks the blob stream and sends only the bytes asked for, and
announces support with `Accept-Ranges: bytes`.

**ETag and Last-Modified.** Blob Storage gives every blob an **ETag**, an opaque version string that
changes on every write. Passing it and `LastModified` to `TypedResults.Stream` lets ASP.NET Core
answer conditional requests: `If-None-Match` with the current ETag gets `304 Not Modified` and no
body, so a cached copy is reused. `etag.ToString("H")` gives the quoted header form.

`BlobOpenReadOptions(allowModifications: false)` pins the read to the ETag seen when the stream
opened. If someone overwrites the blob mid-download, the next chunk fails instead of silently
mixing old and new bytes.

**Content-Disposition.** `fileDownloadName` adds `Content-Disposition: attachment`, so a browser
saves the file instead of opening it inline, under its original name. ASP.NET Core writes both
`filename` (ASCII fallback) and `filename*` (UTF-8), which is how `März` survives.

**404 handling.** The Azure SDK throws `RequestFailedException` for error responses; its `Status`
holds the HTTP status code. The blob can disappear between the lookup and the read, so a `404`
from storage becomes a `404` from the API instead of a `500`.

**Delete.** `DeleteIfExistsAsync` returns `false` instead of throwing when the blob is already gone.
`DeleteSnapshotsOption.IncludeSnapshots` also removes any snapshots (read-only point-in-time
copies), because Blob Storage refuses to delete a blob that still has them.
