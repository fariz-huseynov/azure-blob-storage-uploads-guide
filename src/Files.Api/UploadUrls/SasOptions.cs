using System.ComponentModel.DataAnnotations;

namespace Files.Api.UploadUrls;

public sealed class SasOptions
{
    public const string SectionName = "Sas";

    // Long enough to start one upload, short enough that a leaked URL is soon useless.
    [Range(typeof(TimeSpan), "00:01:00", "01:00:00")]
    public TimeSpan ValidFor { get; set; } = TimeSpan.FromMinutes(10);

    // The SAS starts slightly in the past so a storage clock a little behind ours still accepts it.
    [Range(typeof(TimeSpan), "00:00:00", "00:15:00")]
    public TimeSpan ClockSkew { get; set; } = TimeSpan.FromMinutes(5);
}
