using System.Text.Json.Serialization;

namespace Magpie.Extensions.Sabnzbd;

internal sealed record SabnzbdVersionResponse
{
    [JsonPropertyName("version")]
    public string? Version { get; set; }
}
