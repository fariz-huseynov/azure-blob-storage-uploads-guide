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

    // A received message stays invisible to other readers for this long. It must be longer
    // than processing one file takes, or a second worker picks the same message up.
    [Range(typeof(TimeSpan), "00:00:01", "01:00:00")]
    public TimeSpan VisibilityTimeout { get; set; } = TimeSpan.FromSeconds(30);

    // After this many failed attempts a message moves to the poison queue.
    [Range(1, 100)]
    public int MaxAttempts { get; set; } = 5;

    // True for Azurite. On Azure, Bicep creates the queues and the worker's identity
    // can only process and send messages.
    public bool CreateQueuesIfMissing { get; set; }
}
