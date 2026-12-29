using System;
using System.Net.Http;

using Magpie.Sdk.Extensions;
using Magpie.Sdk.Integrations;

using Microsoft.Extensions.DependencyInjection;

namespace Magpie.Extensions.Deluge;

/// <summary>
/// The Magpie extension for Deluge download clients.
/// </summary>
public sealed class DelugeExtension : IExtension
{
    private static readonly Guid ExtensionId = new("6D1C1690-8B5E-41C4-B435-50A41714C01E");

    /// <inheritdoc />
    public Guid Id => ExtensionId;

    /// <inheritdoc />
    public string Name => Constants.DisplayName;

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services)
    {
        services.AddHttpClient<DelugeClient>()
            .AddUpstreamCooldown(request => request.Options.TryGetValue(
                DelugeSession.AuthenticationScopeKey,
                out var scope) ? scope : null)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false
            });

        services.AddHttpClient(DelugeDownloadClientIntegration.TorrentFileHttpClientName)
            .AddUpstreamCooldown(followRedirects: true, requestTimeout: TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false
            })
            .RemoveAllLoggers();

        services.AddScoped<IDownloadClientIntegration, DelugeDownloadClientIntegration>();
    }
}
