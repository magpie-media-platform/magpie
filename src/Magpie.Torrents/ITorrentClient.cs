using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models.Integrations;

namespace Magpie.Torrents;

internal interface ITorrentClient<in TSettings>
{
    Task<string> GetVersionAsync(TSettings settings, CancellationToken cancellationToken);

    Task<string> AddTorrentAsync(TSettings settings, TorrentPayload payload, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<string, DownloadInfo>> GetDownloadsAsync(
        TSettings settings,
        IReadOnlyCollection<string> hashes,
        CancellationToken cancellationToken);

    Task<bool> RemoveTorrentAsync(
        TSettings settings,
        string hash,
        bool deleteFiles,
        CancellationToken cancellationToken);

    Task<bool> SetPausedAsync(TSettings settings, string hash, bool paused, CancellationToken cancellationToken);
}
