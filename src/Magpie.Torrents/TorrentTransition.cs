using System;
using System.Threading;
using System.Threading.Tasks;

namespace Magpie.Torrents;

internal static class TorrentTransition
{
    internal static async Task<bool> ConfirmAsync(
        Func<Task<bool>> isConfirmed,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (await isConfirmed().ConfigureAwait(false))
        {
            return true;
        }

        await Task.Delay(TimeSpan.FromSeconds(2), timeProvider, cancellationToken).ConfigureAwait(false);
        return await isConfirmed().ConfigureAwait(false);
    }
}
