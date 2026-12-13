using System;

using Magpie.Models.Enums;

namespace Magpie.Models.Arguments;

/// <summary>
/// The creation arguments for an externally authenticated account.
/// </summary>
public sealed record ExternalUserCreate
{
    /// <summary>
    /// The extension that owns the authentication provider.
    /// </summary>
    public required Guid ExtensionId { get; set; }

    /// <summary>
    /// The authentication provider type.
    /// </summary>
    public required string ProviderType { get; set; }

    /// <summary>
    /// The stable account id at the external provider.
    /// </summary>
    public required string ExternalId { get; set; }

    /// <summary>
    /// The username of the account.
    /// </summary>
    public required string Username { get; set; }

    /// <summary>
    /// The email address of the account.
    /// </summary>
    public string? Email { get; set; }

    /// <summary>
    /// The initial role of the account.
    /// </summary>
    public required Role Role { get; set; }
}
