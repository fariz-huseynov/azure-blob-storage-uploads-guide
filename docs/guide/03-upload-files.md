# Step 03 — Upload files

**What you'll do:** accept multipart uploads on `POST /files`, validate size and content type, and stream each file into a blob with a server-generated name.

## Steps

1. Add the upload limits to [appsettings.json](../../src/Files.Api/appsettings.json).

   ```json
   "Uploads": {
     "MaxBytes": 10485760,
     "AllowedContentTypes": [ "application/pdf", "image/png", "image/jpeg", "text/plain" ]
   }
   ```

   | Setting | Value | Meaning |
   |---|---|---|
   | `MaxBytes` | `10485760` | Largest file accepted: 10 MB |
   | `AllowedContentTypes` | PDF, PNG, JPEG, plain text | Declared types the API accepts |

2. Bind them to validated options in [UploadOptions.cs](../../src/Files.Api/Files/UploadOptions.cs).

   ```csharp
   public sealed class UploadOptions
   {
       public const string SectionName = "Uploads";

       // Multipart framing (boundaries, part headers) adds a little on top of the file itself.
       public const long MultipartOverheadBytes = 64 * 1024;

       [Range(1, 100 * 1024 * 1024)]
       public long MaxBytes { get; set; }

       [Required]
       [MinLength(1)]
       public string[] AllowedContentTypes { get; set; } = [];
   }
   ```

3. Build blob names on the server in [BlobNames.cs](../../src/Files.Api/Files/BlobNames.cs).
   A name is `{id}/{safe-name}`: a new GUID, then the file name with anything outside
   `A-Z a-z 0-9 . - _` replaced by `-`.

   ```csharp
   public static string Create(Guid id, string fileName) => $"{id:N}/{SafeName(fileName)}";

   public static bool TryGetId(string blobName, out Guid id)
   {
       var slash = blobName.IndexOf('/');
       id = Guid.Empty;
       return slash > 0 && Guid.TryParseExact(blobName[..slash], "N", out id);
   }
   ```

4. Keep the original file name in blob metadata, URL-encoded, with
   [FileMetadata.cs](../../src/Files.Api/Files/FileMetadata.cs).

   ```csharp
   public const string OriginalName = "originalName";

   public static string EncodeName(string fileName) => Uri.EscapeDataString(Path.GetFileName(fileName));
   ```

   [FileSummary.cs](../../src/Files.Api/Files/FileSummary.cs) now carries the `Id` and that `FileName`,
   and `GET /files` asks for metadata with `new GetBlobsOptions { Traits = BlobTraits.Metadata }`.

5. Add the upload endpoint in [FileEndpoints.cs](../../src/Files.Api/Files/FileEndpoints.cs).

   ```csharp
   // A token-less API called by scripts and other services: no cookies, so no
   // cross-site request forgery risk. Keep antiforgery on if a browser form
   // posts here with cookie authentication.
   files.MapPost("/", UploadFile).DisableAntiforgery();
   ```

   The handler checks the file, then streams it into the blob:

   ```csharp
   if (file.Length == 0)
   {
       return Problem(StatusCodes.Status400BadRequest, "Empty file", "The uploaded file has no content.");
   }

   if (file.Length > limits.MaxBytes)
   {
       return Problem(StatusCodes.Status413PayloadTooLarge, "File too large",
           $"The file is {file.Length} bytes; the limit is {limits.MaxBytes} bytes.");
   }

   // The declared type comes from the client. It is a filter, not proof of what the bytes are.
   var contentType = MediaTypeHeaderValue.TryParse(file.ContentType, out var parsed)
       ? parsed.MediaType.Value
       : null;
   if (contentType is null || !limits.AllowedContentTypes.Contains(contentType, StringComparer.OrdinalIgnoreCase))
   {
       return Problem(StatusCodes.Status415UnsupportedMediaType, "Unsupported file type",
           $"Allowed types: {string.Join(", ", limits.AllowedContentTypes)}.");
   }

   var id = Guid.CreateVersion7();
   var blob = container.GetBlobClient(BlobNames.Create(id, file.FileName));

   BlobContentInfo info;
   await using (var stream = file.OpenReadStream())
   {
       info = await blob.UploadAsync(stream, new BlobUploadOptions
       {
           HttpHeaders = new BlobHttpHeaders { ContentType = contentType },
           Metadata = new Dictionary<string, string>
           {
               [FileMetadata.OriginalName] = FileMetadata.EncodeName(file.FileName),
           },
       }, ct);
   }

   // ...log, then:
   return TypedResults.Created($"/files/{id}", summary);
   ```

6. In [Program.cs](../../src/Files.Api/Program.cs), register the options, set the body limits from
   them, and turn errors into ProblemDetails.

   ```csharp
   builder.Services.AddOptions<UploadOptions>()
       .BindConfiguration(UploadOptions.SectionName)
       .ValidateDataAnnotations()
       .ValidateOnStart();

   // Reject oversized bodies while they stream in, before the form is buffered.
   builder.Services.AddOptions<KestrelServerOptions>()
       .Configure<IOptions<UploadOptions>>((kestrel, uploads) =>
           kestrel.Limits.MaxRequestBodySize = uploads.Value.MaxBytes + UploadOptions.MultipartOverheadBytes);
   builder.Services.AddOptions<FormOptions>()
       .Configure<IOptions<UploadOptions>>((form, uploads) =>
           form.MultipartBodyLengthLimit = uploads.Value.MaxBytes + UploadOptions.MultipartOverheadBytes);

   builder.Services.AddProblemDetails();

   var app = builder.Build();

   // Binding and body-size errors (missing form, body over the limit) carry their own
   // status code: answer 400 or 413 as ProblemDetails instead of a generic 500.
   app.UseExceptionHandler(new ExceptionHandlerOptions
   {
       StatusCodeSelector = ex => ex is BadHttpRequestException bad ? bad.StatusCode : StatusCodes.Status500InternalServerError,
   });
   app.UseStatusCodePages();
   ```

   `BadHttpRequestException` exists in two namespaces; a `using` alias picks
   `Microsoft.AspNetCore.Http.BadHttpRequestException`.

## Check it works

Start Azurite and the API (`docker compose up -d --wait`, `dotnet run --project src/Files.Api`),
then upload a PDF. The name has a space and a non-ASCII letter on purpose:

```bash
curl -i -F "file=@./sample.pdf;type=application/pdf;filename=Invoice März 2026.pdf" http://localhost:5080/files
```

```text
HTTP/1.1 201 Created
Content-Type: application/json; charset=utf-8
Location: /files/01a21c44-7400-7771-a857-8927df7ed85b

{"id":"01a21c44-7400-7771-a857-8927df7ed85b","fileName":"Invoice März 2026.pdf","size":446,"contentType":"application/pdf","lastModified":"2026-11-27T09:09:37+00:00"}
```

The API log shows the server-generated blob name: `Uploaded 01a21c4474007771a8578927df7ed85b/Invoice-M-rz-2026.pdf (446 bytes, application/pdf)`.
List the files:

```bash
curl http://localhost:5080/files
```

```json
[{"id":"01a21c44-7400-7771-a857-8927df7ed85b","fileName":"Invoice März 2026.pdf","size":446,"contentType":"application/pdf","lastModified":"2026-11-27T09:09:37+00:00"}]
```

Each rule answers with its own status code and a ProblemDetails body (`application/problem+json`):

| Request | Status | `title` |
|---|---|---|
| `curl -X POST http://localhost:5080/files` (no form) | 400 | `Bad Request` |
| An empty file | 400 | `Empty file` |
| `-F "file=@./tool.exe;type=application/x-msdownload"` | 415 | `Unsupported file type` |
| A file larger than `MaxBytes` | 413 | `File too large` |
| A body larger than `MaxBytes` + 64 KB | 413 | `Content Too Large` (Kestrel stops reading) |

To try the size limits without a 10 MB file, start the API with a tiny limit:
`dotnet run --project src/Files.Api -- --Uploads:MaxBytes=1000`.

## Why it works

**`IFormFile` in minimal APIs.** A parameter of type `IFormFile` tells ASP.NET Core to read the
request as `multipart/form-data` and bind the part named `file`. The form reader keeps small files
in memory and spills anything over 64 KB to a temporary file on disk, so a 10 MB upload does not sit
in your process memory. `OpenReadStream()` then streams it to Blob Storage. For files much larger
than a few megabytes, the better design is to let the client upload straight to storage; step 05 does that.

**Antiforgery.** Minimal API endpoints that bind forms require antiforgery validation by default.
Antiforgery protects against cross-site request forgery: a hostile page making the user's browser
post a form with the user's cookies. This API uses no cookies, so there is nothing for an attacker to
ride on, and `DisableAntiforgery()` is correct. If you later add cookie authentication and an HTML
form, remove it and add `AddAntiforgery()` and `UseAntiforgery()`.

**Request size limits.** There are three layers. Kestrel's `MaxRequestBodySize` stops reading a body
that is too big while it is still arriving (default 30 MB). `FormOptions.MultipartBodyLengthLimit`
caps the multipart body. The handler's own check gives a clear message about the file itself. The
first two are set slightly above `MaxBytes` because multipart framing adds bytes around the file.

**Content type allow-list.** The `Content-Type` of a part is whatever the client says. The
allow-list stops honest mistakes and casual abuse, but it does not prove the bytes are a PDF. Real
systems add file-signature checks and malware scanning (for example Microsoft Defender for Storage).

**Server-generated blob names.** Using the client's name as the blob path would let two users
overwrite each other's `report.pdf`, and names like `../../x` or very long names would cause
trouble. A new GUID per upload makes every name unique. `Guid.CreateVersion7()` starts with a
timestamp, so blobs list roughly in upload order.

**Blob properties and metadata.** `BlobHttpHeaders.ContentType` is a standard blob property; Blob
Storage returns it as the `Content-Type` header on download. **Metadata** is your own key/value
pairs on a blob. It is sent as `x-ms-meta-*` HTTP headers, which only allow ASCII, so the original
name `Invoice März 2026.pdf` is stored URL-encoded and decoded when listed.

**ProblemDetails** is the standard JSON error format (RFC 9457). `AddProblemDetails` plus
`UseExceptionHandler` and `UseStatusCodePages` makes every error, including unexpected ones, a
ProblemDetails body without stack traces or internal details.
