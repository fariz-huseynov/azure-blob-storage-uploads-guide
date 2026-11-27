using System.ComponentModel.DataAnnotations;

namespace Files.Api.Storage;

public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    // Azure container names: 3-63 lowercase letters, digits and single hyphens.
    [Required]
    [RegularExpression("^[a-z0-9](?!.*--)[a-z0-9-]{1,61}[a-z0-9]$")]
    public string ContainerName { get; set; } = "";
}
