using System;

namespace Magpie.Extensions.OpenIdConnect;

internal static class Constants
{
    internal static readonly Guid ExtensionId = new("bd62432c-3a87-4ea6-9ef6-08b109d52377");

    internal const string GroupName = "magpie.openid-connect";

    internal const string ProviderType = "openid-connect";

    internal const string SchemeName = "magpie-openid-connect";

    internal const string EndpointGroupName = "oidc";

    internal const string LoginPath = "/api/oidc/login";

    internal const string CallbackPath = "/api/oidc/callback";

    internal const string SettingsFingerprintItem = "magpie.settingsFingerprint";

    internal const string ReturnUrlItem = "magpie.returnUrl";
}
