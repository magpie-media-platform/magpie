namespace Magpie.Extensions.Plex.Models;

internal sealed record PlexSection
{
    public string? Key { get; set; }

    public string? Title { get; set; }

    public string? Type { get; set; }
}
