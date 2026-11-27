using System.ComponentModel.DataAnnotations;

namespace Files.Worker;

public sealed class WorkerOptions
{
    public const string SectionName = "Worker";

    [Required]
    [RegularExpression("^[a-z0-9](?!.*--)[a-z0-9-]{1,61}[a-z0-9]$")]
    public string ContainerName { get; set; } = "";

    // How long to wait before asking the queue again when it was empty.
    [Range(typeof(TimeSpan), "00:00:01", "00:05:00")]
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);
}
