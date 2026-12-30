using System.Collections.Generic;

using Magpie.Models.Data;

namespace Magpie.Models.Releases;

/// <summary>
/// The outcome of one run of a release-search query plan.
/// </summary>
public sealed record ReleaseQueryExecution
{
    /// <summary>
    /// The assessed releases that the run collected.
    /// </summary>
    public required IReadOnlyList<EvaluatedRelease> Results { get; init; }

    /// <summary>
    /// The releases that a partial automatic search found not to match.
    /// </summary>
    public IReadOnlyList<Release> RejectedReleases { get; init; } = [];

    /// <summary>
    /// The phases of the plan with the releases and the connection outcomes of each one.
    /// </summary>
    public required IReadOnlyList<ReleaseSearchPhase> ExecutedRoutes { get; init; }

    /// <summary>
    /// The number of connections that the run sent at least one query to.
    /// </summary>
    public int ConnectionsAttempted { get; init; }

    /// <summary>
    /// The number of connections that answered without an error or had nothing to search.
    /// </summary>
    public int ConnectionsSucceeded { get; init; }

    /// <summary>
    /// True if one or more connections failed or were quarantined, so the run returned an incomplete set.
    /// </summary>
    public bool Partial { get; init; }

    /// <summary>
    /// The message that describes why the run is incomplete or could not send a query, or null if it is complete.
    /// </summary>
    public string? Warning { get; init; }
}
