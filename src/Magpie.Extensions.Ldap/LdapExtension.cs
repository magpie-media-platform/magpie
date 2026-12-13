using System;

using Magpie.Sdk.Api;
using Magpie.Sdk.Auth;
using Magpie.Sdk.Configuration;
using Magpie.Sdk.Extensions;
using Magpie.Sdk.UI;

using Microsoft.Extensions.DependencyInjection;

namespace Magpie.Extensions.Ldap;

/// <summary>
/// LDAP authentication and account registration for Magpie.
/// </summary>
public sealed class LdapExtension : IExtension
{
    internal static readonly Guid ExtensionId = new("42481c61-ea02-4b58-a854-c5d4f28db010");
    internal const string GroupName = "magpie.ldap";
    internal const string ProviderType = "ldap";

    /// <inheritdoc />
    public Guid Id => ExtensionId;

    /// <inheritdoc />
    public string Name => "LDAP";

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<ILdapConnectionFactory, LdapConnectionFactory>();
        services.AddScoped<ILdapDirectory, LdapDirectory>();
        services.AddScoped<ICredentialAuthenticationProvider, LdapCredentialProvider>();
        services.AddScoped<IExtensionConfigurationTester, LdapConfigurationTester>();
        services.AddSingleton<IApiEndpointGroup, LdapSettingsEndpointGroup>();
        services.AddSingleton<IExtensionSettingsSchemaProvider, LdapAdminUiProvider>();
        services.AddSingleton<IUIExtensionProvider, LdapAdminUiProvider>();
        services.AddSingleton<IAssetProvider, LdapAdminUiProvider>();
    }
}
