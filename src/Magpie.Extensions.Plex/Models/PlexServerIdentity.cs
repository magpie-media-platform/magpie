namespace Magpie.Extensions.Plex.Models;

internal sealed record PlexServerIdentity
{
    public required string MachineIdentifier { get; set; }

    public string? ServerName { get; set; }

    public string? Version { get; set; }
}
