# Step 07 — Handle poison messages

**What you'll do:** use each message's dequeue count to retry a failing message a set number of times, then move it to a poison queue; make processing skip blobs that are already processed.

## Steps

1. Name the poison queue in [FileUploaded.cs](../../src/Files.Contracts/FileUploaded.cs).

   ```csharp
   // Messages that failed too often are parked here for a person to inspect.
   public const string PoisonQueueName = "files-uploaded-poison";
   ```

2. Make the visibility timeout and the attempt limit settings, in
   [WorkerOptions.cs](../../src/Files.Worker/WorkerOptions.cs) and
   [appsettings.json](../../src/Files.Worker/appsettings.json).

   ```csharp
   // A received message stays invisible to other readers for this long. It must be longer
   // than processing one file takes, or a second worker picks the same message up.
   [Range(typeof(TimeSpan), "00:00:01", "01:00:00")]
   public TimeSpan VisibilityTimeout { get; set; } = TimeSpan.FromSeconds(30);

   // After this many failed attempts a message moves to the poison queue.
   [Range(1, 100)]
   public int MaxAttempts { get; set; } = 5;
   ```

   ```json
   "Worker": {
     "ContainerName": "uploads",
     "PollInterval": "00:00:02",
     "VisibilityTimeout": "00:00:30",
     "MaxAttempts": 5
   }
   ```

3. The worker now uses two queues. In [FileProcessor.cs](../../src/Files.Worker/FileProcessor.cs) it takes
   the `QueueServiceClient` and creates both clients itself, and
   [Program.cs](../../src/Files.Worker/Program.cs) no longer registers a single `QueueClient`.

   ```csharp
   private readonly QueueClient _queue = queueService.GetQueueClient(FileUploaded.QueueName);
   private readonly QueueClient _poisonQueue = queueService.GetQueueClient(FileUploaded.PoisonQueueName);
   ```

   `ExecuteAsync` creates both queues at startup, and `ReceiveMessagesAsync` uses
   `_options.VisibilityTimeout`.

4. Decide per message: unreadable messages go to the poison queue at once; failures are retried until
   `DequeueCount` reaches `MaxAttempts`.

   ```csharp
   if (uploaded is null)
   {
       // Retrying cannot fix a message we cannot read.
       await MoveToPoisonAsync(message, "unreadable message body", ct);
       return;
   }

   try
   {
       var outcome = await ProcessAsync(uploaded, ct);
       await _queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, ct);
       logger.LogInformation("{Outcome} {BlobName}", outcome, uploaded.BlobName);
   }
   catch (Exception ex) when (ex is not OperationCanceledException)
   {
       // Storage errors carry a status and code (e.g. "404 BlobNotFound"); HEAD requests have no message body.
       var error = ex is RequestFailedException storage ? $"{storage.Status} {storage.ErrorCode}" : ex.Message;

       if (message.DequeueCount >= _options.MaxAttempts)
       {
           await MoveToPoisonAsync(message, error, ct);
           return;
       }

       // Not deleted: the message becomes visible again after the visibility timeout.
       logger.LogWarning("Attempt {DequeueCount}/{MaxAttempts} for {BlobName} failed: {Error}",
           message.DequeueCount, _options.MaxAttempts, uploaded.BlobName, error);
   }
   ```

   `uploaded` is `null` when `ToObjectFromJson` throws a `JsonException` or the body is JSON `null`.

5. Move a message by copying it, then deleting the original.

   ```csharp
   private async Task MoveToPoisonAsync(QueueMessage message, string reason, CancellationToken ct)
   {
       // Send first, then delete: a crash in between leaves a duplicate, never a lost message.
       await _poisonQueue.SendMessageAsync(message.Body, cancellationToken: ct);
       await _queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, ct);

       logger.LogError("Moved message {MessageId} to {PoisonQueue} after {DequeueCount} attempt(s): {Reason}",
           message.MessageId, _poisonQueue.Name, message.DequeueCount, reason);
   }
   ```

6. Catch messages the SDK cannot decode. A message that is not valid Base64 never reaches `HandleAsync`:
   without a handler, `ReceiveMessagesAsync` throws a `FormatException` for the whole batch, every time
   the message reappears. [UndecodableMessages.cs](../../src/Files.Worker/UndecodableMessages.cs)
   registers a `MessageDecodingFailed` handler that parks it in the poison queue instead.

   ```csharp
   options.MessageDecodingFailed += async args =>
   {
       if (args.ReceivedMessage is not { } message) return;

       var poison = args.Queue.GetParentQueueServiceClient().GetQueueClient(FileUploaded.PoisonQueueName);
       await poison.SendMessageAsync(message.Body, cancellationToken: args.CancellationToken);
       await args.Queue.DeleteMessageAsync(message.MessageId, message.PopReceipt, args.CancellationToken);

       logger.LogError("Moved message {MessageId} to {PoisonQueue}: not valid Base64", message.MessageId, poison.Name);
   };
   ```

   In the worker's [Program.cs](../../src/Files.Worker/Program.cs), attach it next to the encoding.
   This `ConfigureOptions` overload also passes the service provider, which the handler uses for its logger.

   ```csharp
   clients.AddQueueServiceClient(storage)
       .ConfigureOptions((o, services) =>
       {
           o.MessageEncoding = QueueMessageEncoding.Base64;
           UndecodableMessages.MoveToPoison(o, services);
       });
   ```

7. Make processing idempotent: read the blob's properties first and stop if it is already processed.

   ```csharp
   var blob = _container.GetBlobClient(uploaded.BlobName);
   var properties = (await blob.GetPropertiesAsync(cancellationToken: ct)).Value;

   // At-least-once delivery means the same message can arrive twice: the second time is a no-op.
   if (properties.Metadata.TryGetValue(FileStatus.MetadataKey, out var status) && status == FileStatus.Processed)
   {
       return "Already processed";
   }
   ```

   The metadata merge now reuses `properties.Metadata` instead of a second `GetPropertiesAsync` call.

## Check it works

Produce a message that always fails: upload a file while the worker is **stopped**, then delete the file
before the worker sees the message.

```bash
dotnet run --project src/Files.Api
curl -F "file=@./hello.txt;type=text/plain;filename=gone.txt" http://localhost:5080/files
curl -i -X DELETE http://localhost:5080/files/<id>          # 204
```

Start the worker with a 2-second visibility timeout and 3 attempts, so you don't wait minutes:

```bash
dotnet run --project src/Files.Worker -- --Worker:VisibilityTimeout=00:00:02 --Worker:MaxAttempts=3
```

```text
info: Files.Worker.FileProcessor[0]
      Listening on queue files-uploaded (max 3 attempts, then files-uploaded-poison)
warn: Files.Worker.FileProcessor[0]
      Attempt 1/3 for 01a21c502c377a00b4dfd88b51d7414f/gone.txt failed: 404 BlobNotFound
warn: Files.Worker.FileProcessor[0]
      Attempt 2/3 for 01a21c502c377a00b4dfd88b51d7414f/gone.txt failed: 404 BlobNotFound
fail: Files.Worker.FileProcessor[0]
      Moved message e3a3a713-b454-4beb-ba1c-4accf1792030 to files-uploaded-poison after 3 attempt(s): 404 BlobNotFound
```

The attempts are about two seconds apart: the visibility timeout. Normal uploads keep flowing while
the bad message waits between retries:

```text
info: Files.Worker.FileProcessor[0]
      Processed (sha256 f72557799f5cfe037fe9934106a524d395b0f9276357f57883489613ab5706de) 01a21c4f9f2d71019010b7040cedcd41/ok.pdf
```

A message that is not Base64 at all (sent by another tool without encoding) is moved at once, by the handler:

```text
fail: Files.Worker.UndecodableMessages[0]
      Moved message 2db1e3ec-1514-4456-81a0-b22d27550425 to files-uploaded-poison: not valid Base64
```

To look inside the poison queue, connect Azure Storage Explorer (optional) to the local emulator and
open **Queues › files-uploaded-poison**.

## Why it works

![Flow: a received message is hidden for the visibility timeout; success deletes it, a failure makes it visible again with a higher dequeue count, and at MaxAttempts it moves to the poison queue](./images/queue-retry-poison.svg)

**Why failed messages come back.** A message is only removed when the worker deletes it. When
processing throws, the worker does nothing, so the message becomes visible again after the visibility
timeout and the next receive returns it. That is exactly right for **transient** failures: a timeout, a
throttled request, a restart.

**Dequeue count.** Queue Storage counts how many times each message has been received and returns it as
`QueueMessage.DequeueCount`. The first receive is 1. It is the worker's only memory of past attempts,
and it survives worker restarts because the queue stores it.

**Poison messages.** Some messages fail every time: the blob is gone, the body is corrupt, a bug hits one
specific file. Without a limit such a **poison message** is retried forever, wasting work and filling the
logs. After `MaxAttempts` the worker moves it to a separate **poison queue**. Nothing reads that queue
automatically; it is a place for a person (or a tool) to inspect, fix and re-queue messages. Azure
Functions queue triggers follow the same convention: five attempts, then a `<queue>-poison` queue.
Queue Storage has no built-in dead-letter queue, so the worker does the move itself.

A body that cannot be parsed will never parse, so it goes straight to the poison queue instead of
burning all its attempts. That happens at two levels. The SDK decodes Base64 before your code sees the
message; if that fails, it calls the `MessageDecodingFailed` handler (or, without one, throws for the
whole batch, so one bad message would block good ones and burn their dequeue counts too). JSON parsing
comes next, in `HandleAsync`, and a `JsonException` there means "unreadable message body".

**Idempotent processing.** Delivery is at least once: if the worker processes a file but crashes, or the
visibility timeout ends, before `DeleteMessageAsync`, the message is delivered again. **Idempotent**
means doing it twice has the same effect as doing it once. Checking `status=processed` first makes a
repeat cost one `HEAD` request instead of a full download and hash.

**Choosing the visibility timeout.** Too short, and a slow file reappears while it is still being
processed, so two workers hash it at once and the delete with the first pop receipt fails. Too long, and
a crashed worker's messages wait that long before anyone retries them. Set it comfortably above the
slowest expected processing time.
