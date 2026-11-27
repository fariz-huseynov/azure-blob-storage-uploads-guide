# Step 06 — Process uploads with a queue

**What you'll do:** send a `FileUploaded` message to Azure Queue Storage after each upload, and add a worker service that computes each file's SHA-256 checksum and stamps it on the blob as metadata.

## Steps

1. Create a contracts library and a worker project, and add them to the solution.

   ```bash
   dotnet new classlib -n Files.Contracts -o src/Files.Contracts
   dotnet new worker -n Files.Worker -o src/Files.Worker
   dotnet sln add src/Files.Contracts/Files.Contracts.csproj src/Files.Worker/Files.Worker.csproj
   dotnet add src/Files.Api reference src/Files.Contracts
   dotnet add src/Files.Worker reference src/Files.Contracts
   ```

   Delete the template's `Class1.cs` and `Worker.cs`, and add `<LangVersion>latest</LangVersion>` to both
   new project files, as in step 01.

2. Add the packages.

   ```bash
   dotnet add src/Files.Api package Azure.Storage.Queues
   dotnet add src/Files.Worker package Azure.Storage.Blobs
   dotnet add src/Files.Worker package Azure.Storage.Queues
   dotnet add src/Files.Worker package Microsoft.Extensions.Azure
   dotnet add src/Files.Worker package Microsoft.Extensions.Options.DataAnnotations --version 10.0.12
   ```

   | Package | Version |
   |---|---|
   | `Azure.Storage.Queues` | 12.28.2 |
   | `Microsoft.Extensions.Options.DataAnnotations` | 10.0.12 (same patch as `Microsoft.Extensions.Hosting`) |

3. Define the message and the metadata values both apps share, in
   [FileUploaded.cs](../../src/Files.Contracts/FileUploaded.cs) and
   [FileStatus.cs](../../src/Files.Contracts/FileStatus.cs).

   ```csharp
   // Sent by Files.Api after an upload, read by Files.Worker. Both serialize it as JSON
   // and Base64-encode the queue message.
   public sealed record FileUploaded(Guid FileId, string BlobName, DateTimeOffset UploadedAt)
   {
       public const string QueueName = "files-uploaded";
   }
   ```

   ```csharp
   public static class FileStatus
   {
       public const string MetadataKey = "status";
       public const string Sha256MetadataKey = "sha256";

       public const string Pending = "pending";
       public const string Processed = "processed";
   }
   ```

4. Register a queue client in the API's [Program.cs](../../src/Files.Api/Program.cs), from the same
   `Storage:Service` section as the blob client.

   ```csharp
   builder.Services.AddAzureClients(clients =>
   {
       var storage = builder.Configuration.GetSection("Storage:Service");
       clients.AddBlobServiceClient(storage);
       // Must match the worker: messages are Base64-encoded, as Azure Functions expects.
       clients.AddQueueServiceClient(storage)
           .ConfigureOptions(o => o.MessageEncoding = QueueMessageEncoding.Base64);
   });

   builder.Services.AddSingleton(sp =>
       sp.GetRequiredService<QueueServiceClient>().GetQueueClient(FileUploaded.QueueName));
   ```

   [StorageInitializer.cs](../../src/Files.Api/Storage/StorageInitializer.cs) now also calls
   `queue.CreateIfNotExistsAsync`.

5. After a multipart upload, mark the blob `pending` and send the message
   ([FileEndpoints.cs](../../src/Files.Api/Files/FileEndpoints.cs)).

   ```csharp
   Metadata = new Dictionary<string, string>
   {
       [FileMetadata.OriginalName] = FileMetadata.EncodeName(file.FileName),
       [FileStatus.MetadataKey] = FileStatus.Pending,
   },
   ```

   ```csharp
   // The blob is stored first, then announced. If sending fails the client gets a 500
   // and the file stays "pending"; the reverse order could announce a file that never arrived.
   var message = new FileUploaded(id, blob.Name, time.GetUtcNow());
   await queue.SendMessageAsync(BinaryData.FromObjectAsJson(message), cancellationToken: ct);
   ```

   `FileSummary` gains `Status` (from metadata, `pending` when missing) and `Sha256`, and `GET /files`
   fills them with a small `FileMetadata.Get` helper.

6. Configure the worker. [appsettings.json](../../src/Files.Worker/appsettings.json) holds the
   container name and poll interval; [appsettings.Development.json](../../src/Files.Worker/appsettings.Development.json)
   holds the same Azurite connection string as the API under `Storage:Service`.

   ```json
   "Worker": {
     "ContainerName": "uploads",
     "PollInterval": "00:00:02"
   }
   ```

   [WorkerOptions.cs](../../src/Files.Worker/WorkerOptions.cs) validates both, and
   [Program.cs](../../src/Files.Worker/Program.cs) registers the clients the same way as the API,
   with `QueueMessageEncoding.Base64`, plus `TimeProvider.System` and the hosted service.

7. Write the worker, [FileProcessor.cs](../../src/Files.Worker/FileProcessor.cs). It polls on a
   `PeriodicTimer` and drains the queue on each tick.

   ```csharp
   protected override async Task ExecuteAsync(CancellationToken stoppingToken)
   {
       await queue.CreateIfNotExistsAsync(cancellationToken: stoppingToken);
       logger.LogInformation("Listening on queue {Queue}", queue.Name);

       using var timer = new PeriodicTimer(options.Value.PollInterval, time);
       do
       {
           try
           {
               await DrainQueueAsync(stoppingToken);
           }
           catch (Exception ex) when (ex is not OperationCanceledException)
           {
               // Storage briefly unreachable: log and try again on the next tick.
               logger.LogError(ex, "Polling {Queue} failed", queue.Name);
           }
       }
       while (await timer.WaitForNextTickAsync(stoppingToken));
   }
   ```

   Each message is handled, then deleted only after it succeeded:

   ```csharp
   var uploaded = message.Body.ToObjectFromJson<FileUploaded>()
       ?? throw new InvalidOperationException("Empty message body.");

   var sha256 = await ProcessAsync(uploaded, ct);
   await queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, ct);
   ```

   Processing streams the blob through SHA-256 and writes the result back:

   ```csharp
   string sha256;
   await using (var stream = await blob.OpenReadAsync(cancellationToken: ct))
   {
       sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
   }

   // SetMetadata replaces all metadata, so start from what the blob already has.
   var properties = await blob.GetPropertiesAsync(cancellationToken: ct);
   var metadata = new Dictionary<string, string>(properties.Value.Metadata, StringComparer.OrdinalIgnoreCase)
   {
       [FileStatus.MetadataKey] = FileStatus.Processed,
       [FileStatus.Sha256MetadataKey] = sha256,
   };
   await blob.SetMetadataAsync(metadata, cancellationToken: ct);
   ```

8. Let Azurite accept the Queue SDK's service version. In [docker-compose.yml](../../docker-compose.yml)
   add `--skipApiVersionCheck`, then recreate the container with `docker compose up -d --wait`.

   ```yaml
   # --skipApiVersionCheck: Azure.Storage.Queues 12.28 sends service version 2026-10-06,
   # newer than this Azurite's queue service knows. The requests themselves work.
   command: >
     azurite --blobHost 0.0.0.0 --queueHost 0.0.0.0 --tableHost 0.0.0.0
     --location /data --skipApiVersionCheck
   ```

   Without it the worker stops at startup with
   `400 The API version 2026-10-06 is not supported by Azurite`.

9. Quiet the Azure SDK's expected-error log. `CreateIfNotExistsAsync` gets a `409 ContainerAlreadyExists`
   on every restart, and `Azure.Core` logs every error response as a warning. All four `appsettings*.json`
   files now have:

   ```json
   "Azure": "Warning",
   "Azure.Core": "Error"
   ```

## Check it works

Run the API and the worker in two terminals:

```bash
dotnet run --project src/Files.Api
dotnet run --project src/Files.Worker
```

Upload a file:

```bash
curl -F "file=@./sample.pdf;type=application/pdf;filename=invoice.pdf" http://localhost:5080/files
```

```json
{"id":"01a21c4d-5b2d-776b-b491-8230d60df2c6","fileName":"invoice.pdf","size":446,"contentType":"application/pdf","lastModified":"2026-11-27T09:19:21+00:00","status":"pending","sha256":null}
```

Opened in a browser while the worker is stopped, `http://localhost:5080/files` shows every new file as `pending`:

![GET /files in a browser: two files, invoice-2026-11.pdf and meeting-notes.txt, both with status pending and sha256 null](./images/files-list-pending.png)

Within two seconds the worker logs:

```text
info: Files.Worker.FileProcessor[0]
      Listening on queue files-uploaded
info: Files.Worker.FileProcessor[0]
      Processed 01a21c4d5b2d776bb4918230d60df2c6/invoice.pdf: sha256 f72557799f5cfe037fe9934106a524d395b0f9276357f57883489613ab5706de
```

`curl http://localhost:5080/files` now shows the file as processed:

```json
{"id":"01a21c4d-5b2d-776b-b491-8230d60df2c6","fileName":"invoice.pdf", ... ,"status":"processed","sha256":"f72557799f5cfe037fe9934106a524d395b0f9276357f57883489613ab5706de"}
```

After the worker has run, the same list shows both files processed, each with its checksum:

![GET /files in a browser: both files now have status processed and a 64-character sha256 value](./images/files-list-processed.png)

Compare with a local checksum; the values match:

```bash
shasum -a 256 sample.pdf
```

Files uploaded in earlier steps, or through a SAS URL, show `"status":"pending"`: no message was
sent for them. Stop the worker, upload a file, and start the worker again: the message waited in
the queue and is processed on startup.

## Why it works

**Why a queue.** Hashing, scanning or resizing a file can be slow. Doing it inside the upload request
makes the client wait and ties the API's capacity to the slowest job. A **queue** decouples the two:
the API records "this file needs work" in milliseconds and answers, and the worker does the work at
its own pace. If the worker is down, messages wait; when you need more throughput, run more workers.

**Azure Queue Storage** is the simple queue in a storage account: messages up to 64 KB, kept for up
to 7 days by default, read over HTTP. (Azure Service Bus is the richer broker, with topics, sessions
and dead-letter queues built in.)

**Visibility timeout and at-least-once delivery.** Receiving a message does not remove it. It hides it
for the **visibility timeout** (30 seconds here) and returns a **pop receipt**. The worker deletes the
message with that receipt once the work is done. If the worker crashes first, the message becomes
visible again and another receive gets it. So every message is delivered **at least once**, and
sometimes more than once: the processing must be safe to repeat. Here it is: hashing the same blob
again writes the same metadata.

**Message encoding.** Queue messages are text. `BinaryData.FromObjectAsJson` serializes the record to
JSON; `QueueMessageEncoding.Base64` then Base64-encodes it on send and decodes it on receive. Both apps
must use the same setting, or the worker reads Base64 text where it expects JSON. Base64 is what Azure
Functions queue triggers expect, so a Functions app could consume these messages unchanged.

**Worker services.** `dotnet new worker` creates a console host with dependency injection, configuration
and logging, but no web server. A `BackgroundService` runs `ExecuteAsync` for the life of the host and
gets a cancellation token when the host stops (<kbd>Ctrl</kbd>+<kbd>C</kbd>). `PeriodicTimer` waits
between polls without drifting and stops waiting as soon as the token is cancelled. Passing
`TimeProvider` lets tests drive the timer with a fake clock. The worker drains the queue (up to 16
messages per call) before waiting again, so a burst of uploads is not processed at one batch per tick.

**Streaming the hash.** `SHA256.HashDataAsync(stream)` reads the blob stream in small buffers, so a
1 GB file is hashed without holding it in memory. **Metadata writes replace the whole set**, which is
why the worker reads the current metadata and adds to it; otherwise `originalName` would be lost.

**Direct uploads (SAS)** don't pass through the API, so the API cannot send a message for them. On Azure,
an Event Grid subscription on the storage account's `BlobCreated` event can deliver those
notifications to a queue; Azurite has no Event Grid, so this guide does not wire it up.
