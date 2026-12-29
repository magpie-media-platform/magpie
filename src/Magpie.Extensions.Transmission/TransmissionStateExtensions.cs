using Magpie.Models.Enums;
using Magpie.Torrents;

namespace Magpie.Extensions.Transmission;

internal static class TransmissionStateExtensions
{
    private const int StatusStopped = 0;
    private const int StatusCheckWait = 1;
    private const int StatusCheck = 2;
    private const int StatusDownloadWait = 3;
    private const int StatusDownload = 4;
    private const int StatusSeedWait = 5;
    private const int StatusSeed = 6;

    private const int LocalError = 3;

    internal static bool ConfirmsTransition(this int status, int error, bool paused)
    {
        return error != LocalError &&
                (paused ? status == StatusStopped : status is StatusCheck or StatusDownload or StatusSeed);
    }

    internal static MappingResult ToMappingResult(
        this int status,
        int error,
        string? errorString,
        bool complete)
    {
        if (error == LocalError)
        {
            var reason = string.IsNullOrEmpty(errorString) ? "local error" : errorString;
            return new MappingResult(DownloadStatus.Failed, $"Transmission error: {reason}");
        }

        return status switch
        {
            StatusStopped => complete
                ? new MappingResult(DownloadStatus.Downloaded, StatusReason: null)
                : new MappingResult(DownloadStatus.Paused, StatusReason: null),
            StatusCheckWait or StatusCheck =>
                new MappingResult(DownloadStatus.Downloading, StatusReason: null, HeldByPolicy: true),
            StatusDownloadWait => new MappingResult(DownloadStatus.Queued, StatusReason: null),
            StatusDownload => new MappingResult(DownloadStatus.Downloading, StatusReason: null),
            StatusSeedWait or StatusSeed =>
                new MappingResult(DownloadStatus.Downloaded, StatusReason: null, HeldByPolicy: true),
            _ => new MappingResult(DownloadStatus.Grabbed, $"Transmission status: {status}")
        };
    }
}
