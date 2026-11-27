using System.ComponentModel.DataAnnotations;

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
}
