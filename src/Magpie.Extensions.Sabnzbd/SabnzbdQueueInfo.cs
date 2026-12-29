using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Magpie.Extensions.Sabnzbd;

internal sealed record SabnzbdQueueInfo
{
    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonRequired]
    [JsonPropertyName("slots")]
    public List<SabnzbdQueueSlot> Slots { get; set; } = [];
}
