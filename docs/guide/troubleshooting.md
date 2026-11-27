# Troubleshooting

Errors you may hit with Azure Blob Storage, Queue Storage and Azurite in this guide, what they mean
and how to fix them. The first rows were hit while building the guide.

## Azurite and local setup

| Error | Meaning | Fix |
|---|---|---|
| `400 The API version 2026-10-06 is not supported by Azurite` (worker stops at startup) | The Azure SDK sends a storage service version newer than the Azurite image knows. Here the queue service in Azurite 3.38.0 rejected the version sent by `Azure.Storage.Queues` 12.28. | Pull a newer Azurite tag, or start Azurite with `--skipApiVersionCheck`, as [docker-compose.yml](../../docker-compose.yml) does. The requests themselves work. |
| `Connection refused (127.0.0.1:10000)` or `(…:10001)` | Azurite is not running or not healthy yet. | `docker compose up -d --wait`, then `docker compose ps` should show `healthy`. |
| `Retry failed after 4 tries` | The SDK retried a transient error (here: connection refused) three times, as configured in `AzureDefaults`. | Fix the underlying cause (usually the row above). Retries only hide short outages. |
| `403 Server failed to authenticate the request` on a plain `curl` to port 10000 | Expected: Azurite requires a key or SAS just like Azure. | Use the API, or a SAS URL from `POST /files/upload-url`. |
| `warn: Azure.Core … 409 The specified container already exists` on every start | `CreateIfNotExistsAsync` sends a create request and treats `409` as success, but `Azure.Core` logs every error response. | Harmless. The guide sets `"Azure.Core": "Error"` in logging from step 06. |
| `OptionsValidationException: … 'ContainerName' …` at startup | A setting failed validation, for example a container name with uppercase letters or `_`. | Fix the value in `appsettings.json`; container names are 3-63 lowercase letters, digits and single hyphens. |
| Port `5080` already in use | Another API instance is still running. | Stop it (<kbd>Ctrl</kbd>+<kbd>C</kbd>) or find it with `lsof -i :5080`. |

## Uploads and downloads

| Error | Meaning | Fix |
|---|---|---|
| `500` instead of `400` when the form is missing | Before step 03's `StatusCodeSelector`, a `BadHttpRequestException` from form binding reached the exception handler as a generic error. | Map `BadHttpRequestException` to its own `StatusCode` in `ExceptionHandlerOptions`, as [Program.cs](../../src/Files.Api/Program.cs) does. |
| `Endpoint … contains anti-forgery metadata, but a middleware was not found` | An `IFormFile` endpoint requires antiforgery by default. | For a token-less API, call `.DisableAntiforgery()` on the endpoint. With cookies, add `AddAntiforgery()` and `UseAntiforgery()` instead. |
| `413 Content Too Large` (title from Kestrel) | The request body is larger than `MaxRequestBodySize` (`MaxBytes` + 64 KB). | Raise `Uploads:MaxBytes`, or use a SAS URL for large files. |
| `415 Unsupported file type` | The part's `Content-Type` is not in `Uploads:AllowedContentTypes`. | Send the right type (`curl -F "file=@x.pdf;type=application/pdf"`) or extend the list. |
| `error CS1503: cannot convert from 'BlobTraits' to 'GetBlobsOptions'` | Newer `Azure.Storage.Blobs` versions take a `GetBlobsOptions` object. | `container.GetBlobsAsync(new GetBlobsOptions { Traits = BlobTraits.Metadata }, ct)`. |
| Metadata with non-ASCII characters fails (`InvalidMetadata` / header errors) | Metadata is sent as HTTP headers, which allow ASCII only. | Encode values, as `FileMetadata.EncodeName` does with `Uri.EscapeDataString`. |
| Range requests return the full file with `200` | Range processing needs a seekable stream with a known length. | Use `OpenReadAsync` and `TypedResults.Stream(..., enableRangeProcessing: true)`. |

## SAS URLs

| Error | Meaning | Fix |
|---|---|---|
| `403 AuthorizationFailure` / `Signature did not match` | The URL was changed, used for another blob name, or signed with another key. | Use the exact `uploadUrl` returned by the API. |
| `403 … Signed expiry time … must be after signed start time` / `not valid at this time` | The SAS has expired, or the clocks differ so the start time is in the future. | Ask for a new URL. The API starts every SAS `ClockSkew` (5 minutes) in the past. |
| `403 AuthorizationPermissionMismatch` on GET | The SAS only has create and write (`sp=cw`). | Download through `GET /files/{id}`. |
| `409 BlobAlreadyExists` on PUT | `If-None-Match: *` was sent and the blob exists: the URL was already used. | Ask for a new upload URL. |
| `400 MissingRequiredHeader … x-ms-blob-type` | Put Blob needs to know the blob type. | Send `x-ms-blob-type: BlockBlob`. |
| Browser upload fails with a CORS error | The blob service has no CORS rule for your page's origin. | Add a CORS rule (origin, `PUT`, `x-ms-*` headers) on the storage account. |
| `Upload URLs unavailable` (500) | Before step 10: the client has no account key, so it cannot sign a service SAS. | From step 10 the API signs a user delegation SAS instead. |

## Queue and worker

| Error | Meaning | Fix |
|---|---|---|
| Messages go straight to the poison queue as `unreadable message body` | The body is Base64 but not a `FileUploaded` JSON document, for example the API encodes twice or another tool wrote to the queue. | Use `QueueMessageEncoding.Base64` in both apps and send only `FileUploaded`. |
| `Moved message … to files-uploaded-poison: not valid Base64` | A producer sent the message without Base64 encoding, so the SDK could not decode it and called the `MessageDecodingFailed` handler. | Use `QueueMessageEncoding.Base64` in every producer. |
| `FormatException: The input is not a valid Base-64 string` from `ReceiveMessagesAsync`, repeating | Before step 07's `UndecodableMessages` handler (or with it removed): one undecodable message makes every receive fail for the whole batch. | Register a `MessageDecodingFailed` handler, as [UndecodableMessages.cs](../../src/Files.Worker/UndecodableMessages.cs) does. |
| `404 BlobNotFound` attempts, then `Moved message … to files-uploaded-poison` | The blob was deleted before the worker processed it. | Expected: this is the poison path. Inspect and clear the poison queue. |
| `412 ConditionNotMet` from `SetMetadataAsync` | The blob changed between the worker's read and its metadata write (`If-Match`). | Nothing: the message is retried and the next attempt hashes the new content. |
| `404 MessageNotFound` on delete | The visibility timeout ended before processing finished, so the pop receipt is stale; another receive took the message. | Raise `Worker:VisibilityTimeout` above the slowest processing time. |
| Files uploaded through a SAS URL stay `pending` | Direct uploads bypass the API, so no message is sent. | On Azure, route `BlobCreated` events with Event Grid to the queue. Azurite has no Event Grid. |

## Azure (step 10, not run in this guide)

| Error | Meaning | Fix |
|---|---|---|
| `CredentialUnavailableException` / `DefaultAzureCredential failed to retrieve a token` | No credential source in the chain worked. | On Azure, attach the managed identity to the host and set `AZURE_CLIENT_ID`. Locally, sign in with a developer tool. |
| `403 AuthorizationPermissionMismatch` with Entra ID | The identity lacks a data-plane role. Management roles such as Owner do not grant data access. | Assign the roles from `infra/main.bicep`; role assignments can take a few minutes to apply. |
| `403 KeyBasedAuthenticationNotPermitted` | Shared key access is disabled on the account, and a connection string, account key or service SAS was used. | Use `ServiceUri` with `DefaultAzureCredential` and user delegation SAS. |
| `403` on `CreateIfNotExistsAsync` | The queue roles cannot create queues. | Leave `CreateIfMissing` off on Azure; Bicep creates the container and queues. |
| `az bicep build` prints `A new Bicep release is available` | A notice, not an error. | `az bicep upgrade` if you want the newest compiler. |
