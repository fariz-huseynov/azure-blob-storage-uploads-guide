# Step 08 — Prevent overwrites with ETags

**What you'll do:** add ETag conditions so uploads never replace an existing blob, the worker only writes metadata on the version it hashed, and clients can delete a file only if it has not changed.

## Steps

1. Upload only if the blob does not exist yet, and map a conflict to `409`
   ([FileEndpoints.cs](../../src/Files.Api/Files/FileEndpoints.cs)).

   ```csharp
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
   ```

2. Return the new blob's ETag with the `201` response. The handler takes an `HttpResponse response` parameter.

   ```csharp
   // The client can send this back in If-Match to delete exactly this version.
   response.Headers.ETag = info.ETag.ToString("H");
   ```

3. Accept `If-Match` on delete and pass it to storage.

   ```csharp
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
   ```

4. In the worker, read and write the same version
   ([FileProcessor.cs](../../src/Files.Worker/FileProcessor.cs)).

   ```csharp
   // Read exactly the version whose properties we just fetched.
   var readOptions = new BlobOpenReadOptions(allowModifications: false)
   {
       Conditions = new BlobRequestConditions { IfMatch = properties.ETag },
   };
   await using (var stream = await blob.OpenReadAsync(readOptions, ct))
   {
       sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
   }
   ```

   ```csharp
   // Only if the blob is still the version we hashed. If it changed meanwhile, storage answers
   // 412, the message is retried, and the next attempt hashes the new content.
   await blob.SetMetadataAsync(metadata, new BlobRequestConditions { IfMatch = properties.ETag }, ct);
   ```

5. Make SAS uploads create-only too. In
   [UploadUrlEndpoint.cs](../../src/Files.Api/UploadUrls/UploadUrlEndpoint.cs) add one required header:

   ```csharp
   // Create only: a second PUT with the same URL gets 409 instead of replacing the file.
   ["If-None-Match"] = "*",
   ```

## Check it works

Run Azurite, the API and the worker. Upload a file and note its `ETag`:

```bash
curl -i -F "file=@./sample.pdf;type=application/pdf;filename=contract.pdf" http://localhost:5080/files
```

```text
HTTP/1.1 201 Created
ETag: "0x1F203138EAF1670"
Location: /files/01a21c52-0ff6-7fc9-968d-bd2771a4c66a
```

The worker processes the file a moment later. Writing metadata is a change, so the blob now has a new
ETag. Deleting with the old one fails:

```bash
curl -i -X DELETE -H 'If-Match: "0x1F203138EAF1670"' http://localhost:5080/files/<id>
```

```text
HTTP/1.1 412 Precondition Failed
Content-Type: application/problem+json

{"type":"https://tools.ietf.org/html/rfc9110#section-15.5.13","title":"File changed","status":412,"detail":"The file was modified after you read it. Get it again and retry with the new ETag.", ...}
```

Read the current ETag and delete with it:

```bash
curl -s -D - -o /dev/null http://localhost:5080/files/<id> | grep ETag   # ETag: "0x1BEA430D122E580"
curl -i -X DELETE -H 'If-Match: "0x1BEA430D122E580"' http://localhost:5080/files/<id>
```

```text
HTTP/1.1 204 No Content
```

`DELETE` without `If-Match` still works as before. For the SAS path, request an upload URL, PUT the file
once with all `requiredHeaders` (including `If-None-Match: *`), then PUT again with the same URL:

| PUT | Result |
|---|---|
| First | `201 Created` |
| Second, same URL and headers | `409 The specified blob already exists.` (`x-ms-error-code: BlobAlreadyExists`) |

## Why it works

**Optimistic concurrency.** Two writers can read the same blob, change it, and write it back; the second
write silently erases the first. **Pessimistic** concurrency prevents that with locks (Blob Storage has
leases). **Optimistic** concurrency assumes conflicts are rare: each writer says "only if nothing changed
since I read it", and the loser gets an error and retries. No locks, no waiting.

**ETags as versions.** Every write to a blob (content, properties or metadata) gives it a new **ETag**.
Conditional headers compare against it, and storage evaluates the condition and the write as one atomic
step:

| Header | Meaning | Failure |
|---|---|---|
| `If-None-Match: *` | Only if no blob exists with this name | `409 BlobAlreadyExists` |
| `If-Match: "<etag>"` | Only if the blob's ETag is still this value | `412 ConditionNotMet` |

In the SDK, `ETag.All` is `*`, and `BlobRequestConditions` carries the headers.

**Where each condition is used.**

| Writer | Condition | Protects against |
|---|---|---|
| Multipart upload | `If-None-Match: *` | Replacing an existing blob. GUID names make a clash unlikely; the condition makes it impossible. |
| SAS upload | `If-None-Match: *` (sent by the client) | A retried or repeated `PUT` from an honest client overwriting the file during its 10 minutes |
| Worker metadata | `If-Match` on the ETag it read | Stamping a checksum on content that changed while it was hashing |
| `DELETE` with `If-Match` | The ETag the client last saw | Deleting a file that someone changed after the client looked at it |

The SAS header is only as good as the client: someone who holds the URL can leave it out and overwrite
the blob until the SAS expires. A create-only SAS (`sp=c`) would refuse overwrites by itself, but it also
refuses `Put Block`, which large-file uploads need (step 05), so this guide keeps `sp=cw` with a short
expiry and treats every SAS upload as untrusted.

**Status codes.** `409 Conflict` means the request conflicts with the current state (the file exists).
`412 Precondition Failed` means a condition the client sent is false. For the worker, a `412` is just
another failure: the message is retried and the next attempt reads the new version.
