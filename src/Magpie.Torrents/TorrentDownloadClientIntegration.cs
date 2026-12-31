using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models;
using Magpie.Models.Api;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Integrations;
using Magpie.Sdk.Integrations;
using Magpie.Sdk.Services;

namespace Magpie.Torrents;

internal abstract class TorrentDownloadClientIntegration<TSettings>(
    ITorrentClient<TSettings> client,
    IHttpClientFactory httpClientFactory,
    IIndexerService indexerService,
    string torrentFileClientName) :
    IDownloadClientIntegration,
    IPausableDownloadClient,
    IResumableDownloadClient,
    IValidatesIntegrationSettings
{
    public abstract string ProviderType { get; }

    public abstract string DisplayName { get; }

    public IEnumerable<string> SupportedProtocols => ["torrent"];

    public bool ReportsMissingDownloads => true;

    public abstract IReadOnlyList<SettingSchemaDefinition> SettingsSchema { get; }

    protected abstract TSettings ParseSettings(IReadOnlyDictionary<string, string> settings);

    public Task<IntegrationSettingsValidationResult> ValidateSettingsAsync(
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            ParseSettings(settings);
            return Task.FromResult(new IntegrationSettingsValidationResult { IsValid = true });
        }
        catch (ValidationException ex)
        {
            return Task.FromResult(new IntegrationSettingsValidationResult
            {
                IsValid = false,
                Issues = [new IntegrationSettingsValidationIssue(ex.ValidationResult.MemberNames.First(), ex.Message)]
            });
        }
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
        var parsed = ParseSettings(settings);
        var payload = await TorrentPayload.FetchAsync(
            release,
            context,
            indexerService,
            httpClientFactory,
            torrentFileClientName,
            cancellationToken).ConfigureAwait(false);

        var hash = await client.AddTorrentAsync(parsed, payload, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(hash))
        {
            throw new InvalidOperationException($"{DisplayName} did not confirm the torrent.");
        }

        return new DownloadInfo
        {
            ExternalId = hash.ToLowerInvariant(),
            Status = DownloadStatus.Grabbed
        };
    }

    public async Task<DownloadInfo> GetDownloadAsync(
        string externalId,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalId);
        var result = await client.GetDownloadsAsync(ParseSettings(settings), [externalId], cancellationToken)
            .ConfigureAwait(false);
        return FindDownload(result, externalId);
    }

    public async Task<BatchDownloadStatusResult> GetDownloadsAsync(
        IEnumerable<string> externalIds,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requested = externalIds.Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var statuses = new Dictionary<string, DownloadInfo>(StringComparer.OrdinalIgnoreCase);
        var failures = new Dictionary<string, Exception>(StringComparer.OrdinalIgnoreCase);
        if (requested.Count == 0)
        {
            return new BatchDownloadStatusResult(statuses, failures);
        }

        try
        {
            var results = await client.GetDownloadsAsync(ParseSettings(settings), requested, cancellationToken)
                .ConfigureAwait(false);
            foreach (var id in requested)
            {
                statuses[id] = FindDownload(results, id);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var id in requested)
            {
                failures[id] = ex;
            }
        }

        return new BatchDownloadStatusResult(statuses, failures);
    }

    public Task<bool> RemoveDownloadAsync(
        string downloadId,
        bool deleteFiles,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        return client.RemoveTorrentAsync(ParseSettings(settings), downloadId, deleteFiles, cancellationToken);
    }

    public Task<bool> PauseDownloadAsync(
        string externalId,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalId);
        return client.SetPausedAsync(ParseSettings(settings), externalId, true, cancellationToken);
    }

    public Task<bool> ResumeDownloadAsync(
        string externalId,
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalId);
        return client.SetPausedAsync(ParseSettings(settings), externalId, false, cancellationToken);
    }

    public async Task<ConfigurationTestResult> TestConnectionAsync(
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var version = await client.GetVersionAsync(ParseSettings(settings), cancellationToken)
                .ConfigureAwait(false);
            return new ConfigurationTestResult
            {
                Success = true,
                Message = $"Connected to {DisplayName} {version}"
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure(ConfigurationFailureKind.Transient, $"The request to {DisplayName} timed out.");
        }
        catch (HttpRequestException ex)
        {
            return ex.StatusCode switch
            {
                HttpStatusCode.Unauthorized =>
                    Failure(ConfigurationFailureKind.Auth, "Authentication required or invalid credentials"),
                HttpStatusCode.Forbidden =>
                    Failure(
                        ConfigurationFailureKind.Auth,
                        $"{DisplayName} denied access. Check the credentials and the addresses that it allows."),
                HttpStatusCode.MisdirectedRequest =>
                    Failure(
                        ConfigurationFailureKind.Fatal,
                        $"{DisplayName} does not accept this host name. Add it to the host names that it allows."),
                HttpStatusCode.NotFound =>
                    Failure(ConfigurationFailureKind.NotFound, $"The {DisplayName} RPC endpoint was not found."),
                null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or
                    >= HttpStatusCode.InternalServerError =>
                    Failure(ConfigurationFailureKind.Transient, $"Cannot connect to {DisplayName}."),
                _ => Failure(ConfigurationFailureKind.Fatal, $"{DisplayName} returned HTTP {(int)ex.StatusCode}.")
            };
        }
        catch (ValidationException ex)
        {
            return Failure(ConfigurationFailureKind.Fatal, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failure(ConfigurationFailureKind.Fatal, $"{DisplayName} did not return a valid RPC response.");
        }
    }

    private static ConfigurationTestResult Failure(ConfigurationFailureKind kind, string message)
    {
        return new()
        {
            Success = false,
            FailureKind = kind,
            Message = message
        };
    }

    private static DownloadInfo FindDownload(IReadOnlyDictionary<string, DownloadInfo> results, string id)
    {
        return results.TryGetValue(id, out var info)
            ? info with { ExternalId = id }
            : new DownloadInfo
            {
                ExternalId = id,
                Status = DownloadStatus.Failed,
                StatusReason = "Torrent not found in client"
            };
    }
}
