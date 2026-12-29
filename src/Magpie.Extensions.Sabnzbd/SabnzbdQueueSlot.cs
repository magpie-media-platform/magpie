using System.Text.Json;
using System.Text.Json.Serialization;

namespace Magpie.Extensions.Sabnzbd;

internal sealed record SabnzbdQueueSlot
{
    [JsonPropertyName("nzo_id")]
    public string? NzoId { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("mb")]
    public string? Mb { get; set; }

    [JsonPropertyName("mbleft")]
    public string? MbLeft { get; set; }

    [JsonPropertyName("priority")]
    public JsonElement Priority { get; set; }
}
