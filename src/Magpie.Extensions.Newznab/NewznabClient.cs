using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Magpie.Extensions.Newznab;

internal sealed class NewznabClient(HttpClient httpClient) : INewznabClient
{
    private const int MaximumRedirects = 10;

    private readonly HttpClient _httpClient = httpClient;

    public async Task<string> GetStringAsync(
        Uri uri,
        NewznabSettings settings,
        CancellationToken cancellationToken)
    {
        using var response = await GetAsync(uri, settings, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new NewznabException(
                (int)response.StatusCode,
                $"The indexer returned HTTP {(int)response.StatusCode}.");
        }

        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    public async Task<HttpResponseMessage> GetAsync(
        Uri uri,
        NewznabSettings settings,
        CancellationToken cancellationToken)
    {
        for (var redirects = 0; ; redirects++)
        {
            var response = await _httpClient.GetAsync(uri, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is < 300 or >= 400 || redirects == MaximumRedirects ||
                response.Headers.Location is not { } location ||
                new Uri(uri, location) is not { Scheme: "http" or "https" } target)
            {
                return response;
            }

            response.Dispose();
            if (settings.Exposes(target))
            {
                throw new InvalidOperationException(
                    $"The server redirects to {target.GetLeftPart(UriPartial.Authority)}. " +
                    "Use that address in the base URL, or allow the indexer without a sign-in.");
            }

            uri = target;
        }
    }
}
