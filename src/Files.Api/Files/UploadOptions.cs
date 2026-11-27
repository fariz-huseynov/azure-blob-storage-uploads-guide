using System.ComponentModel.DataAnnotations;
using Microsoft.Net.Http.Headers;

namespace Files.Api.Files;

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

    // Returns the bare media type ("text/plain" from "text/plain; charset=utf-8") when it is
    // allowed, otherwise null. The declared type comes from the client: a filter, not proof.
    public string? AllowedMediaType(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out var parsed)
        && parsed.MediaType.Value is { } mediaType
        && AllowedContentTypes.Contains(mediaType, StringComparer.OrdinalIgnoreCase)
            ? mediaType
            : null;
}
