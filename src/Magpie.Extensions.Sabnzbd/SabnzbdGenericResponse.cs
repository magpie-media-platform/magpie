using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Magpie.Extensions.Sabnzbd;

internal sealed record SabnzbdGenericResponse
{
    [JsonPropertyName("status")]
    public bool? Status { get; set; }

    [JsonPropertyName("error")]
    public JsonElement Error { get; set; }

    [JsonPropertyName("position")]
    public int? Position { get; set; }

    [JsonPropertyName("nzo_ids")]
    public List<string>? NzoIds { get; set; }
}
