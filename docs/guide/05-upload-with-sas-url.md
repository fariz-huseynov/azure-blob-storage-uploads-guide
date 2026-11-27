# Step 05 — Upload directly with a SAS URL

**What you'll do:** add `POST /files/upload-url`, which returns a write-only SAS URL valid for 10 minutes, so a client can upload a file straight to Blob Storage without sending the bytes through your API.

## Steps

1. Add the SAS settings to [appsettings.json](../../src/Files.Api/appsettings.json).

   ```json
   "Sas": {
     "ValidFor": "00:10:00",
     "ClockSkew": "00:05:00"
   }
   ```

   | Setting | Value | Meaning |
   |---|---|---|
   | `ValidFor` | 10 minutes | How long the URL can be used to start an upload |
   | `ClockSkew` | 5 minutes | The SAS start time is set this far in the past |

2. Bind them in [SasOptions.cs](../../src/Files.Api/UploadUrls/SasOptions.cs) with ranges, so a typo
   like `10:00:00` (ten hours) fails at startup.

   ```csharp
   // Long enough to start one upload, short enough that a leaked URL is soon useless.
   [Range(typeof(TimeSpan), "00:01:00", "01:00:00")]
   public TimeSpan ValidFor { get; set; } = TimeSpan.FromMinutes(10);

   // The SAS starts slightly in the past so a storage clock a little behind ours still accepts it.
   [Range(typeof(TimeSpan), "00:00:00", "00:15:00")]
   public TimeSpan ClockSkew { get; set; } = TimeSpan.FromMinutes(5);
   ```

3. Move the content-type check into [UploadOptions.cs](../../src/Files.Api/Files/UploadOptions.cs)
   so the multipart upload and the SAS endpoint share it.

   ```csharp
   // Returns the bare media type ("text/plain" from "text/plain; charset=utf-8") when it is
   // allowed, otherwise null. The declared type comes from the client: a filter, not proof.
   public string? AllowedMediaType(string? contentType) =>
       MediaTypeHeaderValue.TryParse(contentType, out var parsed)
       && parsed.MediaType.Value is { } mediaType
       && AllowedContentTypes.Contains(mediaType, StringComparer.OrdinalIgnoreCase)
           ? mediaType
           : null;
   ```

   In [FileEndpoints.cs](../../src/Files.Api/Files/FileEndpoints.cs) the upload handler now calls it,
   and the 415 answer is a shared helper:

   ```csharp
   if (limits.AllowedMediaType(file.ContentType) is not { } contentType)
   {
       return UnsupportedType(limits);
   }
   ```

4. Add the request and response records,
   [UploadUrlRequest.cs](../../src/Files.Api/UploadUrls/UploadUrlRequest.cs) and
   [UploadUrlResponse.cs](../../src/Files.Api/UploadUrls/UploadUrlResponse.cs).

   ```csharp
   public sealed record UploadUrlRequest(string? FileName, string? ContentType);

   public sealed record UploadUrlResponse(
       Guid Id,
       Uri UploadUrl,
       DateTimeOffset ExpiresOn,
       IReadOnlyDictionary<string, string> RequiredHeaders);
   ```

5. Generate the SAS in [UploadUrlEndpoint.cs](../../src/Files.Api/UploadUrls/UploadUrlEndpoint.cs).

   ```csharp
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
   };

   return TypedResults.Ok(new UploadUrlResponse(id, blob.GenerateSasUri(builder), expiresOn, headers));
   ```

   Before that, the handler returns 400 when `fileName` is missing and 415 when the content type is not allowed.

6. Map the route in the `/files` group and register the options and `TimeProvider` in
   [Program.cs](../../src/Files.Api/Program.cs).

   ```csharp
   files.MapPost("/upload-url", UploadUrlEndpoint.CreateUploadUrl);
   ```

   ```csharp
   builder.Services.AddOptions<SasOptions>()
       .BindConfiguration(SasOptions.SectionName)
       .ValidateDataAnnotations()
       .ValidateOnStart();

   builder.Services.AddSingleton(TimeProvider.System);
   ```

## Check it works

Start Azurite and the API, then ask for an upload URL:

```bash
curl -s -H "Content-Type: application/json" \
  -d '{"fileName":"report.pdf","contentType":"application/pdf"}' \
  http://localhost:5080/files/upload-url
```

```json
{
  "id": "01a21c48-ea2d-7721-ae43-5c445a0c8b8c",
  "uploadUrl": "http://127.0.0.1:10000/devstoreaccount1/uploads/01a21c48ea2d7721ae435c445a0c8b8c/report.pdf?sv=2026-10-06&spr=https,http&st=2026-11-27T09%3A09%3A30Z&se=2026-11-27T09%3A24%3A30Z&sr=b&sp=cw&sig=...",
  "expiresOn": "2026-11-27T09:24:30.31952+00:00",
  "requiredHeaders": {
    "x-ms-blob-type": "BlockBlob",
    "x-ms-blob-content-type": "application/pdf",
    "x-ms-meta-originalName": "report.pdf"
  }
}
```

Upload the file **to Azurite, not to the API**, with the headers it asked for:

```bash
curl -i -X PUT \
  -H "x-ms-blob-type: BlockBlob" \
  -H "x-ms-blob-content-type: application/pdf" \
  -H "x-ms-meta-originalName: report.pdf" \
  --data-binary @./sample.pdf \
  "<uploadUrl>"
```

```text
HTTP/1.1 201 Created
Server: Azurite-Blob/3.38.0
etag: "0x2366F93C047AAC0"
```

`curl http://localhost:5080/files` now lists `report.pdf`, and `GET /files/<id>` downloads it.
The SAS can do nothing else:

| Try | Result |
|---|---|
| `curl "<uploadUrl>"` (read with the same URL) | 403: no read permission |
| PUT to `.../other.pdf` with the same query string | 403: the signature covers one blob name |
| Ask for `"contentType":"application/x-msdownload"` | 415 from the API, no URL issued |

## Why it works

![Sequence diagram: the client asks Files.Api for an upload URL, the API signs a write-only SAS, the client PUTs the file straight to Blob Storage and gets 201 Created](./images/sas-upload-flow.svg)

**Why skip the API for large files.** In step 03 every byte passes through your API: it uses your
bandwidth, CPU and request time, and the size limit is whatever your server can afford. With a
direct upload the API only decides *who may upload what*, and Blob Storage, which is built for
this, receives the bytes. Clients can upload gigabytes without touching your servers.

**SAS (shared access signature).** A SAS is a set of query parameters, signed with a key, that
grants limited access to storage resources for a limited time. Anyone holding the URL has that
access, so treat it like a short-lived password.

| SAS type | Signed with | Scope |
|---|---|---|
| Service SAS | The account key | One container or blob, one service |
| Account SAS | The account key | Several services or resource types |
| User delegation SAS | A key obtained with Microsoft Entra ID credentials | Blob containers or blobs |

This step uses a **service SAS** for one blob. It needs the account key, which the client has here
because it was built from Azurite's connection string; `CanGenerateSasUri` is `false` for a client
without a key. A user delegation SAS is the recommended kind on Azure, because no account key is
involved.

**The query parameters.**

| Parameter | Meaning |
|---|---|
| `sp=cw` | Permissions: create and write. No read, no delete, no list. Create alone allows a single `PUT` of a new blob, but not the block-by-block upload (`Put Block`, `Put Block List`) that SDKs and browser libraries use for large files, so write is included. |
| `sr=b` | Resource: a single blob. |
| `st`, `se` | Start and expiry time (UTC). |
| `spr=https,http` | Allowed protocols. On Azure (an `https` endpoint) the code signs `https` only. |
| `sv` | Storage service version used to sign. |
| `sig` | The HMAC-SHA256 signature over all of the above plus the blob path. |

Change any part, or use it for another blob, and the signature no longer matches.

**Short expiry and clock skew.** Storage checks the expiry when each request starts. A single `PUT`
that started in time finishes even after expiry, but a block-by-block upload sends many requests, and
every one of them must start before the SAS expires. Ten minutes is plenty for the files in this guide;
raise `ValidFor` (up to the one-hour limit) for very large files on slow connections. The start time is five minutes in the
past because clocks on different machines drift; a SAS that "starts in the future" for the storage
service is rejected. `TimeProvider` gives the current time, so a test could pass a fake clock.

**What a SAS cannot enforce.** It does not limit the size of the upload, and the client chooses the
content type and metadata headers. The API returns the headers it expects, but a hostile client can
ignore them. Treat every blob uploaded this way as untrusted input.

**Browsers and CORS.** `curl` does not care, but a browser page on another origin can only PUT to
Blob Storage if the blob service has a CORS rule allowing that origin, the `PUT` method and the
`x-ms-*` headers. You set CORS rules on the storage account (or on Azurite) with
`BlobServiceClient.SetPropertiesAsync` or in the portal. This guide uploads with `curl`, so it
does not set any.
