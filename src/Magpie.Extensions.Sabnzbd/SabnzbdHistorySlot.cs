using System.Text.Json.Serialization;

namespace Magpie.Extensions.Sabnzbd;

internal sealed record SabnzbdHistorySlot
{
    [JsonPropertyName("nzo_id")]
    public string? NzoId { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("fail_message")]
    public string? FailMessage { get; set; }

    [JsonPropertyName("storage")]
    public string? Storage { get; set; }
}
