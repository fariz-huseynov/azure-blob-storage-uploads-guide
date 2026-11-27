namespace Files.Api.UploadUrls;

public sealed record UploadUrlResponse(
    Guid Id,
    Uri UploadUrl,
    DateTimeOffset ExpiresOn,
    IReadOnlyDictionary<string, string> RequiredHeaders);
