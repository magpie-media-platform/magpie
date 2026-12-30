using System;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions.Repositories;
using Magpie.Models;
using Magpie.Models.Arguments;
using Magpie.Models.Enums;
using Magpie.Sdk.Events;
using Magpie.Sdk.Jobs;
using Magpie.Sdk.Services;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Magpie.Core.Jobs.Runtime;

internal sealed class JobCancellationBackgroundService(
    IJobRuntime runtime,
    MagpieHostEnvironment hostEnvironment,
    IServiceScopeFactory scopeFactory,
    IEventBus eventBus,
    JobShutdownSignal shutdownSignal,
    ILogger<JobCancellationBackgroundService> logger,
    TimeProvider timeProvider,
    DatabaseMigrationState databaseMigration) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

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
            using var timer = new PeriodicTimer(PollInterval, timeProvider);
            using var listener = eventBus.CreateListener(
                "job.cancellation.requested",
                localOnly: false,
                callSite: "cancellation");
            await databaseMigration.Completion.WaitAsync(stoppingToken).ConfigureAwait(false);
            await Task.WhenAll(
                ListenAsync(listener, stoppingToken),
                PollAsync(timer, stoppingToken)).ConfigureAwait(false);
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

    private async Task PollAsync(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            if (shutdownSignal.Outstanding.IsEmpty)
            {
                continue;
            }

            try
            {
                var scope = scopeFactory.CreateAsyncScope();
                await using var scopeHandle = scope.ConfigureAwait(false);
                var pending = await scope.ServiceProvider.GetRequiredService<IJobExecutionRepository>()
                    .QueryAllAsync(
                        new JobExecutionQuery
                        {
                            NodeId = hostEnvironment.NodeId,
                            Status = JobExecutionStatus.CancellationRequested
                        },
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                foreach (var execution in pending)
                {
                    if (shutdownSignal.Outstanding.ContainsKey(execution.Id))
                    {
                        await DispatchCancellationAsync(execution.Id, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The runtime failed to check for pending job cancellations");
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
