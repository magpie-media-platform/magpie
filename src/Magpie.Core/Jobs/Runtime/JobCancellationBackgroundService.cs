using System;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models;
using Magpie.Sdk.Events;
using Magpie.Sdk.Jobs;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Magpie.Core.Jobs.Runtime;

internal sealed class JobCancellationBackgroundService(
    IJobRuntime runtime,
    MagpieHostEnvironment hostEnvironment,
    IEventBus eventBus,
    ILogger<JobCancellationBackgroundService> logger,
    DatabaseMigrationState databaseMigration) : BackgroundService
{
    private static bool TryGetJobCancellationRequest(
        MagpieEvent magpieEvent,
        out Guid executionId,
        out string ownerNodeId)
    {
        executionId = default;
        ownerNodeId = string.Empty;
        if (magpieEvent is null ||
            !string.Equals(magpieEvent.Name, "job.cancellation.requested", StringComparison.Ordinal) ||
            !magpieEvent.Context.TryGetValue(MagpieEvents.Keys.ExecutionId, out var rawExecutionId) ||
            !Guid.TryParse(rawExecutionId, out executionId) ||
            !magpieEvent.Context.TryGetValue("execution.ownerNodeId", out var rawOwnerNodeId))
        {
            return false;
        }

        ownerNodeId = rawOwnerNodeId;
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var listener = eventBus.CreateListener(
                "job.cancellation.requested",
                localOnly: false,
                callSite: "cancellation");
            await databaseMigration.Completion.WaitAsync(stoppingToken).ConfigureAwait(false);
            await ListenAsync(listener, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task ListenAsync(IEventListener listener, CancellationToken cancellationToken)
    {
        await foreach (var magpieEvent in listener.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (TryGetJobCancellationRequest(magpieEvent, out var executionId, out var ownerNodeId) &&
                (string.IsNullOrWhiteSpace(ownerNodeId) ||
                    string.Equals(ownerNodeId, hostEnvironment.NodeId, StringComparison.Ordinal)))
            {
                await DispatchCancellationAsync(executionId, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task DispatchCancellationAsync(Guid executionId, CancellationToken cancellationToken)
    {
        try
        {
            await runtime.TryCancelAsync(executionId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "An unhandled error stopped the job cancellation for execution {ExecutionId}",
                executionId);
        }
    }
}
