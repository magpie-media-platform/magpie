using System;

using Magpie.Sdk.Api;
using Magpie.Sdk.Auth;
using Magpie.Sdk.Configuration;
using Magpie.Sdk.Extensions;
using Magpie.Sdk.UI;

using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Magpie.Extensions.OpenIdConnect;

/// <summary>
/// OpenID Connect sign-in and account registration for Magpie.
/// </summary>
public sealed class OpenIdConnectExtension : IExtension
{
    /// <inheritdoc />
    public Guid Id => Constants.ExtensionId;

    /// <inheritdoc />
    public string Name => "OpenID Connect";

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddAuthentication().AddOpenIdConnect(Constants.SchemeName, _ => { });
        services.AddHttpClient(Constants.SchemeName)
            .AddUpstreamCooldown(requestTimeout: TimeSpan.FromSeconds(15));
        services.AddSingleton<OpenIdConnectOptionsSetup>();
        services.AddSingleton<IConfigureOptions<OpenIdConnectOptions>>(
            provider => provider.GetRequiredService<OpenIdConnectOptionsSetup>());
        services.AddScoped<SettingsReader>();
        services.AddScoped<SignInEvents>();
        services.AddScoped<AccountSignIn>();
        services.AddScoped<IExternalSignInProvider, SignInProvider>();
        services.AddSingleton<IApiEndpointGroup, OpenIdConnectEndpointGroup>();
        services.AddSingleton<IExtensionSettingsSchemaProvider, AdminUiProvider>();
        services.AddSingleton<IUIExtensionProvider, AdminUiProvider>();
        services.AddSingleton<IAssetProvider, AdminUiProvider>();
    }
}
