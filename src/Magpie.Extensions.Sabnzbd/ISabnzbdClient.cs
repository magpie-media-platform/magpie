using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Magpie.Extensions.Sabnzbd;

internal interface ISabnzbdClient
{
    Task<string> GetVersionAsync(
        SabnzbdSettings settings,
        CancellationToken cancellationToken);

    Task<SabnzbdQueueResponse> GetQueueAsync(
        SabnzbdSettings settings,
        int? limit,
        CancellationToken cancellationToken);

    Task<SabnzbdHistoryResponse> GetHistoryAsync(
        SabnzbdSettings settings,
        IReadOnlyCollection<string> ids,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> GetCategoriesAsync(
        SabnzbdSettings settings,
        CancellationToken cancellationToken);

    Task<string> AddNzbFileAsync(
        SabnzbdSettings settings,
        byte[] nzbBytes,
        string fileName,
        string? nzbName,
        string? category,
        int? priority,
        CancellationToken cancellationToken);

    Task<bool> DeleteQueueJobAsync(
        SabnzbdSettings settings,
        string nzoId,
        bool deleteFiles,
        CancellationToken cancellationToken);

    Task<bool> DeleteHistoryJobAsync(
        SabnzbdSettings settings,
        string nzoId,
        bool deleteFiles,
        CancellationToken cancellationToken);

    Task<bool> PauseJobAsync(
        SabnzbdSettings settings,
        string nzoId,
        CancellationToken cancellationToken);

    Task<bool> ResumeJobAsync(
        SabnzbdSettings settings,
        string nzoId,
        CancellationToken cancellationToken);

    Task<bool> SetPriorityAsync(
        SabnzbdSettings settings,
        string nzoId,
        int priority,
        CancellationToken cancellationToken);
}
