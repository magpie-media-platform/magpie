using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Magpie.Sdk.Auth;

/// <summary>
/// A provider of sign-in entries for the login page.
/// </summary>
public interface IExternalSignInProvider
{
    /// <summary>
    /// Lists the available sign-in entries.
    /// </summary>
    /// <param name="cancellationToken">The token that cancels the operation</param>
    Task<IReadOnlyList<ExternalSignIn>> ListSignInsAsync(CancellationToken cancellationToken = default);
}
