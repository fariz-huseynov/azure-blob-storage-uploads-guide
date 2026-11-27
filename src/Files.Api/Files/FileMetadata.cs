namespace Files.Api.Files;

// Blob metadata travels as HTTP headers, which allow only ASCII,
// so the original file name is stored URL-encoded.
public static class FileMetadata
{
    public const string OriginalName = "originalName";

    public static string EncodeName(string fileName) => Uri.EscapeDataString(Path.GetFileName(fileName));

    public static string? DecodeName(IDictionary<string, string>? metadata) =>
        metadata is not null && metadata.TryGetValue(OriginalName, out var value)
            ? Uri.UnescapeDataString(value)
            : null;
}
