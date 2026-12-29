using System.Text.Json.Serialization;

namespace Magpie.Extensions.Sabnzbd;

internal sealed record SabnzbdHistoryResponse
{
    [JsonPropertyName("history")]
    public SabnzbdHistoryInfo? History { get; set; }
}
