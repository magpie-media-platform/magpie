namespace Magpie.Extensions.Emby.Models;

internal sealed record SystemInfo
{
    public required string Id { get; set; }

    public string? ServerName { get; set; }

    public string? Version { get; set; }
}
