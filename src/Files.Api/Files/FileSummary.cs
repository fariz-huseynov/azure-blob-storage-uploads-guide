namespace Files.Api.Files;

public sealed record FileSummary(
    Guid Id,
    string FileName,
    long? Size,
    string? ContentType,
    DateTimeOffset? LastModified,
    string Status,
    string? Sha256);
