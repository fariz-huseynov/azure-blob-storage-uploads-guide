namespace Files.Contracts;

// Sent by Files.Api after an upload, read by Files.Worker. Both serialize it as JSON
// and Base64-encode the queue message.
public sealed record FileUploaded(Guid FileId, string BlobName, DateTimeOffset UploadedAt)
{
    public const string QueueName = "files-uploaded";

    // Messages that failed too often are parked here for a person to inspect.
    public const string PoisonQueueName = "files-uploaded-poison";
}
