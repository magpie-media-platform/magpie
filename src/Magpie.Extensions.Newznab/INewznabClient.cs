using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Magpie.Extensions.Newznab;

internal interface INewznabClient
{
    Task<string> GetStringAsync(
        Uri uri,
        NewznabSettings settings,
        CancellationToken cancellationToken);

    Task<HttpResponseMessage> GetAsync(
        Uri uri,
        NewznabSettings settings,
        CancellationToken cancellationToken);
}
