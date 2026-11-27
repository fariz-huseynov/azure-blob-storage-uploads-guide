namespace Files.Contracts;

// Blob metadata keys and values shared by the API (writes "pending", reads all)
// and the worker (writes "processed" and the checksum).
public static class FileStatus
{
    public const string MetadataKey = "status";
    public const string Sha256MetadataKey = "sha256";

    public const string Pending = "pending";
    public const string Processed = "processed";
}
