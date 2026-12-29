using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Magpie.Extensions.Sabnzbd;

internal sealed record SabnzbdHistoryInfo
{
    [JsonRequired]
    [JsonPropertyName("slots")]
    public List<SabnzbdHistorySlot> Slots { get; set; } = [];
}
