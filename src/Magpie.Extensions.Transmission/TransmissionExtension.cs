using System;
using System.Net.Http;

using Magpie.Sdk.Extensions;
using Magpie.Sdk.Integrations;

using Microsoft.Extensions.DependencyInjection;

namespace Magpie.Extensions.Transmission;

/// <summary>
/// The Magpie extension for Transmission download clients.
/// </summary>
public sealed class TransmissionExtension : IExtension
{
    private static readonly Guid ExtensionId = new("A8395EA0-150C-4BA1-802A-33AB3693A957");

    /// <inheritdoc />
    public Guid Id => ExtensionId;

    /// <inheritdoc />
    public string Name => Constants.DisplayName;

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services)
    {
        services.AddHttpClient<TransmissionClient>()
            .AddUpstreamCooldown(request => request.Headers.Authorization is { } authorization
                ? $"{request.RequestUri!.AbsolutePath}:{authorization}"
                : null)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false
            });

        services.AddHttpClient(TransmissionDownloadClientIntegration.TorrentFileHttpClientName)
            .AddUpstreamCooldown(followRedirects: true, requestTimeout: TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false
            })
            .RemoveAllLoggers();

        services.AddScoped<IDownloadClientIntegration, TransmissionDownloadClientIntegration>();
    }
}
