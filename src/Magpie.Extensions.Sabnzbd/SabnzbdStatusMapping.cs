using System;
using System.Globalization;
using System.Text.Json;

using Magpie.Models.Enums;
using Magpie.Models.Integrations;

namespace Magpie.Extensions.Sabnzbd;

internal static class SabnzbdStatusMapping
{
    internal static bool IsForced(SabnzbdQueueSlot slot)
    {
        return slot.Priority.ValueKind == JsonValueKind.String && slot.Priority.GetString() == "Force";
    }

    internal static bool IsHeldByQueue(SabnzbdQueueSlot slot, bool queuePaused)
    {
        return queuePaused && !IsForced(slot) && slot.Status is "Downloading" or "Fetching" or "Checking";
    }

    public static DownloadInfo ProjectQueueSlot(string externalId, SabnzbdQueueSlot slot, bool queuePaused)
    {
        if (slot is null)
        {
            throw new ArgumentNullException(nameof(slot));
        }

        decimal? progress = null;
        if (decimal.TryParse(slot.Mb, NumberStyles.Number, CultureInfo.InvariantCulture, out var size) &&
            decimal.TryParse(slot.MbLeft, NumberStyles.Number, CultureInfo.InvariantCulture, out var left))
        {
            progress = size > 0 ? Math.Clamp((size - left) / size * 100m, 0m, 100m) : 0m;
        }

        var (status, reason) = IsHeldByQueue(slot, queuePaused)
            ? (DownloadStatus.Paused, "SABnzbd queue paused")
            : MapQueueStatus(slot.Status);

        return new DownloadInfo
        {
            ExternalId = externalId,
            Status = status,
            StatusReason = reason,
            ProgressPercent = progress,
            OutputPath = null,
        };
    }

    public static DownloadInfo ProjectHistorySlot(string externalId, SabnzbdHistorySlot slot)
    {
        if (slot is null)
        {
            throw new ArgumentNullException(nameof(slot));
        }

        var (status, reason, progress) = MapHistoryStatus(slot.Status, slot.FailMessage);
        if (status == DownloadStatus.Downloaded && string.IsNullOrWhiteSpace(slot.Storage))
        {
            status = DownloadStatus.Downloading;
            reason = "Waiting for the final download path";
            progress = 99m;
        }

        return new DownloadInfo
        {
            ExternalId = externalId,
            Status = status,
            StatusReason = reason,
            ProgressPercent = progress,
            OutputPath = status == DownloadStatus.Downloaded ? slot.Storage : null,
        };
    }

    private static (DownloadStatus Status, string? Reason) MapQueueStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return (DownloadStatus.Grabbed, "SABnzbd returned no queue state");
        }

        return status switch
        {
            "Paused" => (DownloadStatus.Paused, null),
            "Queued" => (DownloadStatus.Queued, null),
            "Downloading" => (DownloadStatus.Downloading, null),
            "Propagating" => (DownloadStatus.Queued, "Propagating"),
            "Fetching" => (DownloadStatus.Downloading, "Fetching"),
            "QuickCheck" => (DownloadStatus.Downloading, "QuickCheck"),
            "Verifying" => (DownloadStatus.Downloading, "Verifying"),
            "Repairing" => (DownloadStatus.Downloading, "Repairing"),
            "Extracting" => (DownloadStatus.Downloading, "Extracting"),
            "Moving" => (DownloadStatus.Downloading, "Moving"),
            "Running" => (DownloadStatus.Downloading, "Running"),
            "Completed" => (DownloadStatus.Downloading, "Waiting for history"),
            "Failed" => (DownloadStatus.Failed, "SABnzbd queue failure"),
            _ => (DownloadStatus.Downloading, $"SABnzbd state: {status}"),
        };
    }

    private static (DownloadStatus Status, string? Reason, decimal? Progress) MapHistoryStatus(
        string? status,
        string? failMessage)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return (DownloadStatus.Grabbed, "SABnzbd returned no history state", null);
        }

        return status switch
        {
            "Completed" => (DownloadStatus.Downloaded, null, 100m),
            "Queued" => (DownloadStatus.Queued, status, 99m),
            "Failed" => (DownloadStatus.Failed,
                !string.IsNullOrWhiteSpace(failMessage) ? failMessage : "SABnzbd history failure", null),
            _ => (DownloadStatus.Downloading, status, 99m),
        };
    }
}
