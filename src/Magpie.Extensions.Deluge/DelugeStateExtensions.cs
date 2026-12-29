using Magpie.Models.Enums;
using Magpie.Torrents;

namespace Magpie.Extensions.Deluge;

internal static class DelugeStateExtensions
{
    internal static MappingResult ToMappingResult(
        this string? state,
        string? message,
        decimal progress,
        double ratio,
        double stopRatio,
        bool stopAtRatio,
        bool sessionPaused)
    {
        if (string.IsNullOrEmpty(state))
        {
            return new MappingResult(DownloadStatus.Grabbed, "Deluge returned no state");
        }

        var ratioReached = stopAtRatio && stopRatio >= 0 && ratio >= stopRatio;
        return state switch
        {
            "Error" => new MappingResult(
                DownloadStatus.Failed,
                string.IsNullOrEmpty(message) ? "Deluge state: Error" : $"Deluge error: {message}"),
            "Paused" => progress >= 100m
                ? new MappingResult(
                    DownloadStatus.Downloaded,
                    StatusReason: null,
                    HeldByPolicy: sessionPaused && !ratioReached)
                : new MappingResult(DownloadStatus.Paused, StatusReason: null),
            "Checking" or "Moving" =>
                new MappingResult(DownloadStatus.Downloading, StatusReason: null, HeldByPolicy: true),
            "Allocating" or "Downloading" =>
                new MappingResult(DownloadStatus.Downloading, StatusReason: null),
            "Seeding" =>
                new MappingResult(DownloadStatus.Downloaded, StatusReason: null, HeldByPolicy: !ratioReached),
            "Queued" when progress >= 100m =>
                new MappingResult(DownloadStatus.Downloaded, StatusReason: null, HeldByPolicy: !ratioReached),
            "Queued" => new MappingResult(DownloadStatus.Queued, StatusReason: null),
            _ => new MappingResult(DownloadStatus.Grabbed, $"Deluge state: {state}")
        };
    }
}
