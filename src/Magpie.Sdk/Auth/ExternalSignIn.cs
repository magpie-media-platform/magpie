namespace Magpie.Sdk.Auth;

/// <summary>
/// A sign-in entry on the login page.
/// </summary>
public sealed record ExternalSignIn
{
    /// <summary>
    /// The button label.
    /// </summary>
    public required string Name { get; set; }

    /// <summary>
    /// The site-relative path that starts the sign-in.
    /// </summary>
    public required string Path { get; set; }
}
