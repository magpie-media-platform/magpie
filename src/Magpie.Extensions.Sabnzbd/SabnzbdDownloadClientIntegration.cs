using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models;
using Magpie.Models.Api;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Integrations;
using Magpie.Sdk.Integrations;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.Sabnzbd;

internal sealed class SabnzbdDownloadClientIntegration(
    ILogger<SabnzbdDownloadClientIntegration> logger,
    ISabnzbdClient client,
    IHttpClientFactory httpClientFactory,
    IIndexerService indexerService) :
    IDownloadClientIntegration,
    IPausableDownloadClient,
    IResumableDownloadClient,
    IForcableDownloadClient,
    IValidatesIntegrationSettings
{
    public const string NzbFileHttpClientName = "magpie.sabnzbd.nzbfile";
    private static readonly string[] SupportedProtocolsArray = [Constants.UsenetProtocol];

    // Older versions do not filter the history by job ID reliably.
    private static readonly Version MinimumVersion = new(3, 3);

    private readonly ILogger<SabnzbdDownloadClientIntegration> _logger = logger;
    private readonly ISabnzbdClient _client = client;
    private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;
    private readonly IIndexerService _indexerService = indexerService;

    public string ProviderType => Constants.ProviderTypeId;

    public string DisplayName => Constants.DisplayName;

    public IEnumerable<string> SupportedProtocols => SupportedProtocolsArray;

    public IReadOnlyList<SettingSchemaDefinition> SettingsSchema { get; } =
    [
        new()
        {
            Key = SabnzbdSettings.HostKey,
            Type = DataType.String,
            DisplayName = "Host",
            Description = "Base URL of the SABnzbd WebUI (e.g. http://localhost:8080).",
            Required = true,
            Placeholder = "http://localhost:8080",
        },
        new()
        {
            Key = SabnzbdSettings.ApiKeyKey,
            Type = DataType.String,
            DisplayName = "API Key",
            Description = "SABnzbd API key found in Config > General.",
            Required = true,
            Secret = true,
        },
        new()
        {
            Key = SabnzbdSettings.CategoryKey,
            Type = DataType.String,
            DisplayName = "Category",
            DefaultValue = SabnzbdSettings.DefaultCategory,
            Description = "SABnzbd category applied to added downloads. Defaults to 'magpie'.",
        },
        new()
        {
            Key = SabnzbdSettings.PausedKey,
            Type = DataType.Boolean,
            DisplayName = "Add as paused",
            DefaultValue = "false",
            Description = "When true, downloads are added to SABnzbd in a paused state.",
        },
        new()
        {
            Key = SabnzbdSettings.PriorityKey,
            Type = DataType.String,
            DisplayName = "Priority",
            DefaultValue = "0",
            Description = "Priority in SABnzbd: -2 (Paused), -1 (Low), 0 (Normal), 1 (High), 2 (Force).",
        },
    ];

    public Task<IntegrationSettingsValidationResult> ValidateSettingsAsync(
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        var issues = new List<IntegrationSettingsValidationIssue>();

        try
        {
            _ = SabnzbdSettings.Parse(settings);
        }
        catch (ArgumentException ex)
        {
            var key = ex.Message.Contains(SabnzbdSettings.HostKey, StringComparison.Ordinal)
                ? SabnzbdSettings.HostKey
                : ex.Message.Contains(SabnzbdSettings.PriorityKey, StringComparison.Ordinal)
                    ? SabnzbdSettings.PriorityKey
                    : SabnzbdSettings.ApiKeyKey;
            issues.Add(new IntegrationSettingsValidationIssue(key, ex.Message));
        }

        return Task.FromResult(new IntegrationSettingsValidationResult
        {
            IsValid = issues.Count == 0,
            Issues = issues,
        });
    }

    public Task<DownloadInfo> DownloadReleaseAsync(
        Release release,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        return DownloadReleaseAsync(release, new ReleaseGrabContext(), settings, cancellationToken);
    }

    public async Task<DownloadInfo> DownloadReleaseAsync(
        Release release,
        ReleaseGrabContext context,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        if (release is null)
        {
            throw new ArgumentNullException(nameof(release));
        }

        SabnzbdSettings parsed;
        try
        {
            parsed = SabnzbdSettings.Parse(settings);
        }
        catch (ArgumentException)
        {
            throw new ReleasePayloadRejectedException("The SABnzbd settings are invalid.", transient: true);
        }

        if (release.InfoUrl is null)
        {
            throw new ReleasePayloadRejectedException("The release has no download URL.");
        }

        if (!release.InfoUrl.IsAbsoluteUri ||
            !(release.InfoUrl.Scheme is "http" or "https"))
        {
            throw new ReleasePayloadRejectedException(
                "The release must have an absolute HTTP or HTTPS URL.");
        }

        byte[] nzbBytes;
        string? contentType;
        try
        {
            (nzbBytes, contentType) = await DownloadNzbBytesAsync(
                release.InfoUrl,
                context,
                cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException ||
            ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ReleasePayloadRejectedException("The NZB download failed before upload.", transient: true);
        }

        NzbValidation.ValidateNzbPayload(nzbBytes, contentType);

        var fileName = InferNzbFileName(release.InfoUrl, release.Title);
        var priority = parsed.AddPaused ? -2 : parsed.Priority;

        string nzoId;
        try
        {
            nzoId = await _client.AddNzbFileAsync(
                parsed,
                nzbBytes,
                fileName,
                release.Title,
                parsed.Category,
                priority,
                cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SabnzbdAuthenticationException)
        {
            throw new ReleasePayloadRejectedException("SABnzbd denied access to the upload.", transient: true);
        }
        catch (SabnzbdAddRejectedException ex)
        {
            throw new ReleasePayloadRejectedException(ex.Message, ex.Transient);
        }

        return new DownloadInfo
        {
            ExternalId = nzoId,
            Status = DownloadStatus.Grabbed,
        };
    }

    public async Task<DownloadInfo> GetDownloadAsync(
        string externalId,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(externalId))
        {
            throw new ArgumentException("An external ID is required.", nameof(externalId));
        }

        var batch = await GetDownloadsAsync([externalId], settings, cancellationToken).ConfigureAwait(false);
        if (batch.Failures.TryGetValue(externalId, out var failure))
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return batch.Statuses[externalId];
    }

    public async Task<BatchDownloadStatusResult> GetDownloadsAsync(
        IEnumerable<string> externalIds,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        if (externalIds is null)
        {
            throw new ArgumentNullException(nameof(externalIds));
        }

        var remaining = new HashSet<string>(
            externalIds.Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);
        var statuses = new Dictionary<string, DownloadInfo>(StringComparer.OrdinalIgnoreCase);
        var failures = new Dictionary<string, Exception>(StringComparer.OrdinalIgnoreCase);
        if (remaining.Count == 0)
        {
            return new BatchDownloadStatusResult(statuses, failures);
        }

        var parsed = SabnzbdSettings.Parse(settings);
        try
        {
            var queue = await _client.GetQueueAsync(parsed, null, cancellationToken).ConfigureAwait(false);
            var paused = queue.Queue!.Status == "Paused";

            var active = queue.Queue.Slots.FirstOrDefault(slot => slot.Status == "Downloading");
            foreach (var slot in queue.Queue.Slots)
            {
                if (slot.NzoId is { } id && remaining.TryGetValue(id, out var requestedId))
                {
                    statuses[requestedId] = SabnzbdStatusMapping.ProjectQueueSlot(
                        requestedId,
                        slot,
                        paused);
                    if (!paused && slot != active && slot.Status == "Downloading" &&
                        !SabnzbdStatusMapping.IsForced(slot))
                    {
                        statuses[requestedId] = statuses[requestedId] with { Status = DownloadStatus.Queued };
                    }

                    remaining.Remove(requestedId);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            foreach (var id in remaining)
            {
                failures[id] = ex;
            }

            return new BatchDownloadStatusResult(statuses, failures);
        }

        const int batchSize = 50;
        var pending = remaining.ToArray();
        for (var offset = 0; offset < pending.Length; offset += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ids = new ArraySegment<string>(pending, offset, Math.Min(batchSize, pending.Length - offset));
            var batch = new HashSet<string>(ids, remaining.Comparer);
            try
            {
                var history = await _client.GetHistoryAsync(parsed, batch, cancellationToken).ConfigureAwait(false);
                foreach (var slot in history.History!.Slots)
                {
                    if (slot.NzoId is { } id && batch.TryGetValue(id, out var requestedId))
                    {
                        statuses[requestedId] = SabnzbdStatusMapping.ProjectHistorySlot(requestedId, slot);
                        batch.Remove(requestedId);
                    }
                }

                foreach (var id in batch)
                {
                    statuses[id] = new DownloadInfo
                    {
                        ExternalId = id,
                        Status = DownloadStatus.Failed,
                        StatusReason = "Download not found in client",
                    };
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException ||
                !cancellationToken.IsCancellationRequested)
            {
                foreach (var id in batch)
                {
                    failures[id] = ex;
                }
            }
        }

        return new BatchDownloadStatusResult(statuses, failures);
    }

    public async Task<bool> RemoveDownloadAsync(
        string downloadId,
        bool deleteFiles,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(downloadId))
        {
            throw new ArgumentException("A download ID is required.", nameof(downloadId));
        }

        var parsed = SabnzbdSettings.Parse(settings);

        var queue = await _client.GetQueueAsync(parsed, null, cancellationToken).ConfigureAwait(false);
        if (queue.Queue?.Slots?.Any(s =>
            string.Equals(s.NzoId, downloadId, StringComparison.OrdinalIgnoreCase)) == true)
        {
            if (!await _client.DeleteQueueJobAsync(parsed, downloadId, deleteFiles, cancellationToken)
                .ConfigureAwait(false))
            {
                throw new InvalidOperationException("SABnzbd refused to remove the job.");
            }

            return true;
        }

        var history = await _client.GetHistoryAsync(parsed, [downloadId], cancellationToken).ConfigureAwait(false);
        var job = history.History?.Slots.FirstOrDefault(slot =>
            string.Equals(slot.NzoId, downloadId, StringComparison.OrdinalIgnoreCase));

        if (job is null)
        {
            return false;
        }

        if (job.Status is not ("Queued" or "Failed" or "Completed"))
        {
            throw new InvalidOperationException("SABnzbd cannot remove a job during post-processing.");
        }

        if (deleteFiles && job.Status == "Completed")
        {
            throw new InvalidOperationException("SABnzbd cannot delete the files of a completed job.");
        }

        if (!await _client.DeleteHistoryJobAsync(parsed, downloadId, deleteFiles, cancellationToken)
            .ConfigureAwait(false))
        {
            throw new InvalidOperationException("SABnzbd refused to remove the job.");
        }

        return true;
    }

    public async Task<bool> PauseDownloadAsync(
        string externalId,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(externalId))
        {
            throw new ArgumentException("An external ID is required.", nameof(externalId));
        }

        var parsed = SabnzbdSettings.Parse(settings);
        return await _client.PauseJobAsync(parsed, externalId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> ResumeDownloadAsync(
        string externalId,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(externalId))
        {
            throw new ArgumentException("An external ID is required.", nameof(externalId));
        }

        var parsed = SabnzbdSettings.Parse(settings);
        return await _client.ResumeJobAsync(parsed, externalId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> ForceStartDownloadAsync(
        string externalId,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(externalId))
        {
            throw new ArgumentException("An external ID is required.", nameof(externalId));
        }

        var parsed = SabnzbdSettings.Parse(settings);
        return await _client.SetPriorityAsync(parsed, externalId, 2, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigurationTestResult> TestConnectionAsync(
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        SabnzbdSettings parsed;
        try
        {
            parsed = SabnzbdSettings.Parse(settings);
        }
        catch (ArgumentException ex)
        {
            return new ConfigurationTestResult
            {
                Success = false,
                Message = ex.Message,
                FailureKind = ConfigurationFailureKind.Fatal,
            };
        }

        try
        {
            var version = await _client.GetVersionAsync(parsed, cancellationToken).ConfigureAwait(false);
            var number = string.Concat(version.TakeWhile(c => char.IsDigit(c) || c == '.'));
            if (Version.TryParse(number, out var parsedVersion) && parsedVersion < MinimumVersion)
            {
                return new ConfigurationTestResult
                {
                    Success = false,
                    Message = $"SABnzbd {version} is too old. Use version {MinimumVersion} or later.",
                    FailureKind = ConfigurationFailureKind.Fatal,
                };
            }

            await _client.GetQueueAsync(parsed, 1, cancellationToken).ConfigureAwait(false);
            return new ConfigurationTestResult
            {
                Success = true,
                Message = $"Connected to SABnzbd {version}",
                FailureKind = ConfigurationFailureKind.None,
            };
        }
        catch (SabnzbdAuthenticationException ex)
        {
            return new ConfigurationTestResult
            {
                Success = false,
                Message = ex.Message,
                FailureKind = ConfigurationFailureKind.Auth,
            };
        }
        catch (JsonException)
        {
            return new ConfigurationTestResult
            {
                Success = false,
                Message = "The server did not return a valid SABnzbd response.",
                FailureKind = ConfigurationFailureKind.Fatal,
            };
        }
        catch (Exception ex) when (ex is HttpRequestException ||
            ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("The SABnzbd connection test failed for {Host}.", parsed.Host);
            return new ConfigurationTestResult
            {
                Success = false,
                Message = "Could not contact SABnzbd.",
                FailureKind = ConfigurationFailureKind.Transient,
            };
        }
    }

    private static string InferNzbFileName(Uri nzbUrl, string releaseTitle)
    {
        var segments = nzbUrl.Segments;
        for (var i = segments.Length - 1; i >= 0; i--)
        {
            var segment = segments[i].TrimEnd('/');
            if (segment.EndsWith(".nzb", StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(segment);
            }
        }

        if (!string.IsNullOrWhiteSpace(releaseTitle))
        {
            return $"{releaseTitle.Trim()}.nzb";
        }

        return "release.nzb";
    }

    private async Task<(byte[] Bytes, string? ContentType)> DownloadNzbBytesAsync(
        Uri nzbUrl,
        ReleaseGrabContext context,
        CancellationToken cancellationToken)
    {
        var response = context.IndexerConnectionId is { } connectionId
            ? await _indexerService.FetchPayloadAsync(connectionId, nzbUrl, cancellationToken).ConfigureAwait(false)
            : null;

        if (response is null)
        {
            using var httpClient = _httpClientFactory.CreateClient(NzbFileHttpClientName);
            response = await httpClient.GetAsync(nzbUrl, cancellationToken).ConfigureAwait(false);
        }

        using (response)
        {
            var contentType = response.Content.Headers.ContentType?.MediaType;
            var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var transient = (int)response.StatusCode is 401 or 403 or 408 or 429 or >= 500;
                throw new ReleasePayloadRejectedException(
                    $"The indexer returned HTTP {(int)response.StatusCode} instead of an .nzb file.",
                    transient);
            }

            return (bytes, contentType);
        }
    }
}
