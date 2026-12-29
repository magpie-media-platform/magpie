using System;
using System.Net.Http;

using Magpie.Sdk.Extensions;
using Magpie.Sdk.Http;
using Magpie.Sdk.Integrations;
using Magpie.Sdk.Releases;

using Microsoft.Extensions.DependencyInjection;

namespace Magpie.Extensions.Torznab;

/// <summary>
/// The Magpie extension for Torznab indexers.
/// </summary>
public sealed class TorznabExtension : IExtension
{
    /// <inheritdoc />
    public Guid Id { get; } = new("13db81a9-25af-4840-9a19-c04265ea9c9d");

    /// <inheritdoc />
    public string Name => Constants.DisplayName;

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services)
    {
        services.AddHttpClient(Constants.HttpClientName)
            .ConfigureHttpClient((provider, client) =>
            {
                client.Timeout = provider.GetRequiredService<HttpOptions>().Timeout;
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Magpie");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            })
            .RemoveAllLoggers();
        services.AddScoped<IIndexerIntegration, TorznabIndexerIntegration>();
        services.AddSingleton<IReleaseComparer, TorznabReleaseComparer>();
    }
}
