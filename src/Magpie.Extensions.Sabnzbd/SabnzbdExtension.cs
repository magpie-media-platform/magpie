using System;
using System.Net.Http;

using Magpie.Sdk.Diagnostics;
using Magpie.Sdk.Extensions;
using Magpie.Sdk.Integrations;

using Microsoft.Extensions.DependencyInjection;

namespace Magpie.Extensions.Sabnzbd;

/// <summary>
/// The Magpie extension for SABnzbd download clients.
/// </summary>
public sealed class SabnzbdExtension : IExtension
{
    private static readonly Guid ExtensionId = new("B3A0904F-C004-4F1E-BD4A-32AA9E9B3D72");

    /// <inheritdoc />
    public Guid Id => ExtensionId;

    /// <inheritdoc />
    public string Name => Constants.DisplayName;

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services)
    {
        services.AddHttpClient<ISabnzbdClient, SabnzbdClient>()
            .AddUpstreamCooldown(request => request.Properties.TryGetValue(
                SabnzbdClient.AuthenticationScopeKey,
                out var scope) ? scope as string : null)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
            });

        services.AddHttpClient(SabnzbdDownloadClientIntegration.NzbFileHttpClientName)
            .AddUpstreamCooldown(followRedirects: true, requestTimeout: TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
            })
            .RemoveAllLoggers();

        services.AddScoped<IDownloadClientIntegration, SabnzbdDownloadClientIntegration>();
        services.AddScoped<IDiagnosticCheck, SabnzbdCategoryDiagnostic>();
    }
}
