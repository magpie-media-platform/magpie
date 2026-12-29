using System.Text.Json.Serialization;

namespace Magpie.Extensions.Sabnzbd;

internal sealed record SabnzbdQueueResponse
{
    [JsonPropertyName("queue")]
    public SabnzbdQueueInfo? Queue { get; set; }
}
