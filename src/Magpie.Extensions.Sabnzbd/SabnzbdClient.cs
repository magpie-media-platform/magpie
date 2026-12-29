using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Magpie.Extensions.Sabnzbd;

internal sealed class SabnzbdClient(HttpClient httpClient) : ISabnzbdClient
{
    public const string AuthenticationScopeKey = "magpie.sabnzbd.auth_scope";

    private async Task<T> SendAsync<T>(
        SabnzbdSettings settings,
        string query,
        CancellationToken cancellationToken,
        HttpContent? content = null)
        where T : class
    {
        var authenticated = query != "mode=version";
        var path = $"api?{query}&output=json";
        if (authenticated)
        {
            path += $"&apikey={Uri.EscapeDataString(settings.ApiKey)}";
        }

        var method = content is null ? HttpMethod.Get : HttpMethod.Post;
        using var request = new HttpRequestMessage(method, new Uri(settings.Host, path)) { Content = content };
        if (authenticated)
        {
            request.Properties[AuthenticationScopeKey] = settings.ApiKey;
        }

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new SabnzbdAuthenticationException(
                authenticated || response.StatusCode == HttpStatusCode.Unauthorized
                    ? "Authentication required or invalid API key"
                    : "SABnzbd blocked the connection. Check host_whitelist under Config > Special, and the " +
                        "external internet access under Config > General.");
        }

        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Expected an object from SABnzbd.");
        }

        if (root.TryGetProperty("error", out var error) &&
            error.ValueKind == JsonValueKind.String &&
            error.GetString() is { } message &&
            (message.Contains("API Key", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("apikey", StringComparison.OrdinalIgnoreCase)))
        {
            if (content is not null &&
                ((root.TryGetProperty("status", out var status) && status.ValueKind != JsonValueKind.False) ||
                 (root.TryGetProperty("nzo_ids", out var ids) && ids.ValueKind != JsonValueKind.Null &&
                    (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() > 0))))
            {
                throw new JsonException("SABnzbd did not confirm whether it accepted the upload.");
            }

            throw new SabnzbdAuthenticationException("SABnzbd rejected the API key.");
        }

        return root.Deserialize<T>() ?? throw new JsonException("SABnzbd returned no result.");
    }

    public async Task<string> GetVersionAsync(
        SabnzbdSettings settings,
        CancellationToken cancellationToken)
    {
        var result = await SendAsync<SabnzbdVersionResponse>(settings, "mode=version", cancellationToken)
            .ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(result.Version)
            ? result.Version
            : throw new JsonException("SABnzbd returned no version.");
    }

    public async Task<SabnzbdQueueResponse> GetQueueAsync(
        SabnzbdSettings settings,
        int? limit,
        CancellationToken cancellationToken)
    {
        var query = limit.HasValue ? $"mode=queue&limit={limit.Value}" : "mode=queue";
        var result = await SendAsync<SabnzbdQueueResponse>(settings, query, cancellationToken).ConfigureAwait(false);
        if (result.Queue?.Slots is null || result.Queue.Slots.Any(slot => string.IsNullOrWhiteSpace(slot?.NzoId)))
        {
            throw new JsonException("SABnzbd returned an invalid queue.");
        }

        return result;
    }

    public async Task<SabnzbdHistoryResponse> GetHistoryAsync(
        SabnzbdSettings settings,
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken)
    {
        var result = await ReadHistoryAsync(settings, ids, string.Empty, cancellationToken).ConfigureAwait(false);
        var missing = ids.Except(result.History!.Slots.Select(slot => slot.NzoId!)).ToArray();
        if (missing.Length > 0)
        {
            var archived = await ReadHistoryAsync(settings, missing, "&archive=1", cancellationToken)
                .ConfigureAwait(false);
            result.History.Slots.AddRange(archived.History!.Slots);
        }

        return result;
    }

    private async Task<SabnzbdHistoryResponse> ReadHistoryAsync(
        SabnzbdSettings settings,
        IReadOnlyCollection<string> ids,
        string options,
        CancellationToken cancellationToken)
    {
        // SABnzbd applies the configured history limit when the request omits it.
        var query = $"mode=history&nzo_ids={string.Join(",", ids.Select(Uri.EscapeDataString))}" +
            $"&limit={ids.Count}{options}";
        var result = await SendAsync<SabnzbdHistoryResponse>(settings, query, cancellationToken).ConfigureAwait(false);
        if (result.History?.Slots is null || result.History.Slots.Any(slot => string.IsNullOrWhiteSpace(slot?.NzoId)))
        {
            throw new JsonException("SABnzbd returned an invalid history.");
        }

        return result;
    }

    public async Task<IReadOnlyList<string>> GetCategoriesAsync(
        SabnzbdSettings settings,
        CancellationToken cancellationToken)
    {
        var result = await SendAsync<Dictionary<string, string[]>>(settings, "mode=get_cats", cancellationToken)
            .ConfigureAwait(false);
        return result.TryGetValue("categories", out var categories) && categories is not null
            ? categories
            : throw new JsonException("SABnzbd returned no categories.");
    }

    public async Task<string> AddNzbFileAsync(
        SabnzbdSettings settings,
        byte[] nzbBytes,
        string fileName,
        string? nzbName,
        string? category,
        int? priority,
        CancellationToken cancellationToken)
    {
        if (settings is null)
        {
            throw new ArgumentNullException(nameof(settings));
        }

        if (nzbBytes is null || nzbBytes.Length == 0)
        {
            throw new ArgumentException("NZB bytes must not be empty.", nameof(nzbBytes));
        }

        using var multipart = new MultipartFormDataContent();

        var fileContent = new ByteArrayContent(nzbBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/x-nzb");
        if (fileName.Any(c => c is '"' or '/' or '\\' || char.IsControl(c)))
        {
            fileName = "release.nzb";
        }

        multipart.Add(fileContent, "name", fileName);

        if (!string.IsNullOrWhiteSpace(nzbName))
        {
            multipart.Add(new StringContent(nzbName.Replace('/', '_')), "nzbname");
        }

        if (!string.IsNullOrWhiteSpace(category))
        {
            multipart.Add(new StringContent(category), "cat");
        }

        if (priority.HasValue)
        {
            multipart.Add(
                new StringContent(priority.Value.ToString(CultureInfo.InvariantCulture)),
                "priority");
        }

        var result = await SendAsync<SabnzbdGenericResponse>(
            settings,
            "mode=addfile",
            cancellationToken,
            multipart).ConfigureAwait(false);

        if (result.Status is false && result.NzoIds is null or { Count: 0 })
        {
            var transient = result.Error.ValueKind == JsonValueKind.String &&
                NzbValidation.IsTemporaryError(result.Error.GetString()!);
            throw new SabnzbdAddRejectedException("SABnzbd rejected the NZB file.", transient);
        }

        if (result.Status is not true || result.NzoIds is not { Count: 1 } ||
            string.IsNullOrWhiteSpace(result.NzoIds[0]))
        {
            throw new JsonException("SABnzbd did not confirm the job ID.");
        }

        return result.NzoIds[0];
    }

    public async Task<bool> DeleteQueueJobAsync(
        SabnzbdSettings settings,
        string nzoId,
        bool deleteFiles,
        CancellationToken cancellationToken)
    {
        var delFiles = deleteFiles ? "1" : "0";
        var query = $"mode=queue&name=delete&value={Uri.EscapeDataString(nzoId)}" +
            $"&del_files={delFiles}";

        return await SendGenericActionAsync(settings, query, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> DeleteHistoryJobAsync(
        SabnzbdSettings settings,
        string nzoId,
        bool deleteFiles,
        CancellationToken cancellationToken)
    {
        var delFiles = deleteFiles ? "1" : "0";
        var query = $"mode=history&name=delete&value={Uri.EscapeDataString(nzoId)}" +
            $"&del_files={delFiles}";

        return await SendGenericActionAsync(settings, query, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> PauseJobAsync(
        SabnzbdSettings settings,
        string nzoId,
        CancellationToken cancellationToken)
    {
        var query = $"mode=queue&name=pause&value={Uri.EscapeDataString(nzoId)}";

        return await SendGenericActionAsync(settings, query, cancellationToken).ConfigureAwait(false) &&
            await GetQueueStatusAsync(settings, nzoId, cancellationToken).ConfigureAwait(false) == "Paused";
    }

    public async Task<bool> ResumeJobAsync(
        SabnzbdSettings settings,
        string nzoId,
        CancellationToken cancellationToken)
    {
        var query = $"mode=queue&name=resume&value={Uri.EscapeDataString(nzoId)}";

        return await SendGenericActionAsync(settings, query, cancellationToken).ConfigureAwait(false) &&
            await GetQueueStatusAsync(settings, nzoId, cancellationToken).ConfigureAwait(false)
                is "Downloading" or "Fetching" or "Checking";
    }

    private async Task<string?> GetQueueStatusAsync(
        SabnzbdSettings settings,
        string nzoId,
        CancellationToken cancellationToken)
    {
        var queue = await GetQueueAsync(settings, null, cancellationToken).ConfigureAwait(false);
        var slot = queue.Queue!.Slots.FirstOrDefault(candidate => candidate.NzoId == nzoId);
        return slot is null || SabnzbdStatusMapping.IsHeldByQueue(slot, queue.Queue.Status == "Paused")
            ? null
            : slot.Status;
    }

    public async Task<bool> SetPriorityAsync(
        SabnzbdSettings settings,
        string nzoId,
        int priority,
        CancellationToken cancellationToken)
    {
        var query = $"mode=queue&name=priority&value={Uri.EscapeDataString(nzoId)}" +
            $"&value2={priority}";

        var result = await SendAsync<SabnzbdGenericResponse>(settings, query, cancellationToken).ConfigureAwait(false);
        return result.Position is >= 0;
    }

    private async Task<bool> SendGenericActionAsync(
        SabnzbdSettings settings,
        string query,
        CancellationToken cancellationToken)
    {
        var result = await SendAsync<SabnzbdGenericResponse>(settings, query, cancellationToken).ConfigureAwait(false);
        return result.Status ?? throw new JsonException("SABnzbd did not confirm the action.");
    }
}
