namespace Files.Api.Files;

public sealed record FileSummary(string Name, long? Size, string? ContentType, DateTimeOffset? LastModified);
