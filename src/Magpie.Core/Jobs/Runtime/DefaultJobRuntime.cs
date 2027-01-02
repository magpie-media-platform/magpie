using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions;
using Magpie.Abstractions.Jobs;
using Magpie.Abstractions.Repositories;
using Magpie.Core.Config;
using Magpie.Core.Events;
using Magpie.Core.Observability;
using Magpie.Models;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Jobs;
using Magpie.Sdk.Jobs;
using Magpie.Sdk.Services;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Magpie.Core.Jobs.Runtime;

internal sealed class DefaultJobRuntime(
    IJobExecutionScopeFactory jobExecutionScopeFactory,
    IServiceScopeFactory scopeFactory,
    IJobRegistry registry,
    MagpieHostEnvironment hostEnvironment,
    IEventBus eventBus,
    JobShutdownSignal shutdownSignal,
    DatabaseMigrationState databaseMigration,
    JobRuntimeOptions jobRuntimeOptions,
    TimeProvider timeProvider,
    ILogger<DefaultJobRuntime> logger) : IJobRuntime
{
    private sealed class RunningExecution(CancellationTokenSource cts)
    {
        public CancellationTokenSource Cts { get; } = cts;
        public bool OperatorCancelled { get; set; }
        public bool LeaseLost { get; set; }
    }

    private const string OutcomeCompleted = "completed";

    private const string OutcomeFailed = "failed";

    private const string OutcomeCancelled = "cancelled";

    private static readonly TimeSpan MaxHeartbeatInterval = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _heartbeatInterval =
        TimeSpan.FromTicks(Math.Min(MaxHeartbeatInterval.Ticks, jobRuntimeOptions.RunningStaleCutoff.Ticks / 3));

    private readonly IJobExecutionScopeFactory _jobExecutionScopeFactory = jobExecutionScopeFactory;
    private readonly IServiceScopeFactory _scopeFactory = scopeFactory;
    private readonly IJobRegistry _registry = registry;
    private readonly IEventBus _eventBus = eventBus;
    private readonly ILogger<DefaultJobRuntime> _logger = logger;
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ConcurrentDictionary<Guid, RunningExecution> _running = new();
    private readonly JobShutdownSignal _shutdownSignal = shutdownSignal;
    private readonly DatabaseMigrationState _databaseMigration = databaseMigration;
    private string _nodeId = hostEnvironment.NodeId;

    private volatile bool _disposing;

    public string Name => "in-process";

    public Task InitializeAsync(string nodeId, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(nodeId))
        {
            _nodeId = nodeId;
        }

        _logger.LogInformation("Job runtime {RuntimeName} is ready for node {NodeId}", Name, _nodeId);
        return Task.CompletedTask;
    }

    public async Task ExecuteAsync(Guid executionId, CancellationToken cancellationToken = default)
    {
        var repos = _scopeFactory.CreateAsyncScope();
        await using var reposHandle = repos.ConfigureAwait(false);
        var executions = repos.ServiceProvider.GetRequiredService<IJobExecutionRepository>();
        var transactionManager = repos.ServiceProvider.GetRequiredService<ITransactionManager>();
        var retryPolicy = repos.ServiceProvider.GetRequiredService<IJobRetryPolicy>();
        var defaultRetryPolicy = repos.ServiceProvider.GetRequiredService<DefaultJobRetryPolicy>();

        var execution = await executions.GetByIdAsync(executionId, default).ConfigureAwait(false);
        if (execution is null)
        {
            _logger.LogWarning("Job execution {ExecutionId} disappeared before it ran", executionId);
            return;
        }

        var alreadyStartedByThisNode = execution.Status is JobExecutionStatus.Running &&
            string.Equals(execution.NodeId, _nodeId, StringComparison.Ordinal);
        if (execution.Status is not JobExecutionStatus.Queued && !alreadyStartedByThisNode)
        {
            return;
        }

        if (!alreadyStartedByThisNode && !_databaseMigration.IsSchemaKnown)
        {
            _logger.LogDebug(
                "Job execution {ExecutionId} stays queued because the database schema is newer than this node",
                executionId);
            return;
        }

        if (!_registry.TryGetJobSpec(execution.JobType, out var spec))
        {
            _logger.LogError(
                "No job handler exists for job type {JobType}, so the runtime will mark execution {ExecutionId}" +
                " as failed",
                execution.JobType,
                executionId);
            JobsTelemetry.FailuresTotal.Add(
                1,
                new KeyValuePair<string, object?>("job.type", execution.JobType),
                new KeyValuePair<string, object?>("reason_kind", "no_handler"));
            var noHandlerReason = $"No handler registered for job type {execution.JobType}";
            var failedByThisRun = execution.Status is JobExecutionStatus.Running
                ? await executions.TryMarkRunningFailedAsync(executionId, noHandlerReason, default)
                    .ConfigureAwait(false)
                : await executions.TryMarkQueuedFailedAsync(executionId, noHandlerReason, default)
                    .ConfigureAwait(false);
            if (failedByThisRun)
            {
                await _eventBus.PublishAsync(
                    JobEventBuilder.BuildJobExecutionFailedEvent(execution.Id, execution.JobType, noHandlerReason) with
                    {
                        CorrelationId = execution.CorrelationId
                    },
                    default).ConfigureAwait(false);
            }

            return;
        }

        if (!alreadyStartedByThisNode)
        {
            var claimed = await executions.TryStartAsync(executionId, _nodeId, default)
                .ConfigureAwait(false);
            if (!claimed)
            {
                _logger.LogDebug(
                    "This node failed to claim job execution {ExecutionId} because another node took it, or " +
                    "another execution holds the same lock partition",
                    executionId);
                return;
            }
        }

        var failurePolicy = spec.FailurePolicy;

        var jobCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _shutdownSignal.Cancellation.Token);
        var runningEntry = new RunningExecution(jobCts);
        if (!_running.TryAdd(executionId, runningEntry))
        {
            jobCts.Dispose();
            return;
        }

        _shutdownSignal.Outstanding[executionId] =
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        JobExecution? registeredState;
        try
        {
            registeredState = await executions.GetByIdAsync(executionId, default).ConfigureAwait(false);
        }
        catch
        {
            _running.TryRemove(executionId, out _);
            CompleteShutdownTracking(executionId);
            jobCts.Dispose();
            throw;
        }

        if (registeredState?.Status is JobExecutionStatus.CancellationRequested)
        {
            runningEntry.OperatorCancelled = true;
            await jobCts.CancelAsync().ConfigureAwait(false);
        }
        else if (registeredState?.Status is not JobExecutionStatus.Running)
        {
            _running.TryRemove(executionId, out _);
            CompleteShutdownTracking(executionId);
            jobCts.Dispose();
            return;
        }

        DistributedContextPropagator.Current.ExtractTraceIdAndState(
            execution.TriggerContext,
            static (object? carrier, string key, out string? value, out IEnumerable<string>? values) =>
            {
                values = null;
                value = ((IDictionary<string, string>)carrier!).TryGetValue(key, out var found) ? found : null;
            },
            out var traceParent,
            out var traceState);
        var links = ActivityContext.TryParse(traceParent, traceState, isRemote: true, out var triggerContext)
            ? new[] { new ActivityLink(triggerContext) }
            : null;
        using var activity = JobsTelemetry.Source.StartActivity(
            $"job {execution.JobType}",
            ActivityKind.Internal,
            parentContext: default,
            tags: null,
            links: links);
        if (activity is not null)
        {
            activity.SetTag("job.execution_id", executionId);
            activity.SetTag("job.type", execution.JobType);
            activity.SetTag("job.trigger_mode", GetTriggerMode(execution));
            activity.SetTag("job.execution_mode", execution.ExecutionMode.ToString());
            activity.SetTag("job.attempt", execution.Attempt ?? 1);
            activity.SetTag("job.lock_partition_kind", spec.ConcurrencyScope.ToString());
            activity.SetTag("job.correlation_id", execution.CorrelationId);
            activity.SetTag("job.parent_execution_id", execution.ParentExecutionId);
            activity.SetTag("job.node_id", _nodeId);
        }

        var startedTimestamp = Stopwatch.GetTimestamp();
        var outcome = OutcomeCompleted;

        using var heartbeatCts = new CancellationTokenSource();
        var heartbeatPump = RunHeartbeatPumpAsync(executionId, heartbeatCts.Token);

        try
        {
            var jobExecutionScope = _jobExecutionScopeFactory.CreateScope(executionId);

            await using var _ = jobExecutionScope.ConfigureAwait(false);
            jobExecutionScope.SetParentContext(executionId, execution.CorrelationId);

            if (!jobExecutionScope.TryGetHandler(spec, out var handler))
            {
                _logger.LogError(
                    "No job handler exists for job type {JobType}, so the runtime will mark execution " +
                    "{ExecutionId} as failed",
                    execution.JobType,
                    executionId);
                JobsTelemetry.FailuresTotal.Add(
                    1,
                    new KeyValuePair<string, object?>("job.type", execution.JobType),
                    new KeyValuePair<string, object?>("reason_kind", "no_handler"));
                outcome = OutcomeFailed;
                var noHandlerReason = $"No handler registered for job type {execution.JobType}";
                activity?.SetStatus(ActivityStatusCode.Error, noHandlerReason);
                var failedByThisRun = await executions
                    .TryMarkRunningFailedAsync(executionId, noHandlerReason, default)
                    .ConfigureAwait(false);
                if (failedByThisRun)
                {
                    await _eventBus.PublishAsync(
                        JobEventBuilder.BuildJobExecutionFailedEvent(
                            execution.Id,
                            execution.JobType,
                            noHandlerReason) with
                        {
                            CorrelationId = execution.CorrelationId
                        },
                        default).ConfigureAwait(false);
                }

                return;
            }

            var jobContext = new JobContext(
                ExecutionId: executionId,
                ScheduleTriggerId: execution.ScheduleTriggerId,
                EventTriggerId: execution.EventTriggerId,
                ManualTriggerUserId: execution.CreatedByUserId,
                ExecutionMode: execution.ExecutionMode,
                Parameters: execution.Parameters,
                Event: execution.EventTriggerId is null
                    ? null
                    : execution.TriggerContext.ToMagpieEvent(),
                CorrelationId: execution.CorrelationId);

            await handler.ExecuteAsync(jobContext, jobCts.Token).ConfigureAwait(false);
            await jobExecutionScope.FlushProgressAsync(jobCts.Token).ConfigureAwait(false);
            var completedByThisRun = await executions
                .TryMarkRunningCompletedAsync(executionId, default)
                .ConfigureAwait(false);
            if (!completedByThisRun)
            {
                var cancelledByThisRun = await executions
                    .TryMarkCancellationRequestedCancelledAsync(executionId, reason: null, default)
                    .ConfigureAwait(false);
                if (cancelledByThisRun)
                {
                    outcome = OutcomeCancelled;
                    activity?.AddEvent(new ActivityEvent("cancelled"));
                    _logger.LogInformation(
                        "An operator cancelled job execution {ExecutionId} ({JobType})",
                        executionId,
                        execution.JobType);
                }
            }

            activity?.SetStatus(ActivityStatusCode.Ok);

            _logger.LogDebug(
                "The job handler returned for execution {ExecutionId} ({JobType})",
                executionId,
                execution.JobType);
        }
        catch (OperationCanceledException) when (jobCts.IsCancellationRequested)
        {
            var hostShutdown = cancellationToken.IsCancellationRequested ||
                _shutdownSignal.Cancellation.Token.IsCancellationRequested ||
                _disposing;
            if (runningEntry.OperatorCancelled)
            {
                outcome = OutcomeCancelled;
                activity?.AddEvent(new ActivityEvent("cancelled"));
                activity?.SetStatus(ActivityStatusCode.Ok);
                var cancelledByThisRun = await executions
                    .TryMarkCancellationRequestedCancelledAsync(executionId, reason: null, default)
                    .ConfigureAwait(false);
                if (cancelledByThisRun)
                {
                    _logger.LogInformation(
                        "An operator cancelled job execution {ExecutionId} ({JobType})",
                        executionId,
                        execution.JobType);
                }
            }
            else if (runningEntry.LeaseLost)
            {
                const string reason = "Lost the execution lease to another node";
                outcome = OutcomeFailed;
                activity?.SetStatus(ActivityStatusCode.Error, reason);
                _logger.LogWarning(
                    "Job execution {ExecutionId} ({JobType}) stopped because node {NodeId} lost its lease",
                    executionId,
                    execution.JobType,
                    _nodeId);
            }
            else if (hostShutdown)
            {
                const string reason = "Interrupted by host shutdown";
                outcome = OutcomeFailed;
                activity?.SetStatus(ActivityStatusCode.Error, reason);
                var interruption = await TransitionInterruptedAsync(
                    executions,
                    transactionManager,
                    defaultRetryPolicy,
                    execution,
                    reason)
                    .ConfigureAwait(false);
                if (interruption.Transitioned)
                {
                    JobsTelemetry.FailuresTotal.Add(
                        1,
                        new KeyValuePair<string, object?>("job.type", execution.JobType),
                        new KeyValuePair<string, object?>("reason_kind", "host_shutdown"));
                    JobsTelemetry.RetriesTotal.Add(
                        1,
                        new KeyValuePair<string, object?>("job.type", execution.JobType));
                    _logger.LogWarning(
                        "The host shutdown interrupted execution {ExecutionId} ({JobType}), so the runtime " +
                        "requeued it as execution {NextExecutionId}",
                        executionId,
                        execution.JobType,
                        interruption.Retry?.Id);
                }
                else
                {
                    var cancelledByThisRun = await executions
                        .TryMarkCancellationRequestedCancelledAsync(executionId, reason: null, default)
                        .ConfigureAwait(false);
                    if (cancelledByThisRun)
                    {
                        outcome = OutcomeCancelled;
                        activity?.AddEvent(new ActivityEvent("cancelled"));
                        activity?.SetStatus(ActivityStatusCode.Ok);
                        _logger.LogInformation(
                            "An operator cancelled job execution {ExecutionId} ({JobType})",
                            executionId,
                            execution.JobType);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            outcome = OutcomeFailed;
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            activity?.SetTag("error.type", ex.GetType().FullName);
            JobsTelemetry.FailuresTotal.Add(
                1,
                new KeyValuePair<string, object?>("job.type", execution.JobType),
                new KeyValuePair<string, object?>("reason_kind", "exception"));
            _logger.LogError(ex, "Job execution {ExecutionId} ({JobType}) failed", executionId, execution.JobType);
            var failedByThisRun = await TransitionFailureAsync(
                executions,
                transactionManager,
                retryPolicy,
                execution,
                failurePolicy,
                ex.Message)
                .ConfigureAwait(false);
            if (!failedByThisRun)
            {
                var cancelledByThisRun = await executions
                    .TryMarkCancellationRequestedCancelledAsync(executionId, ex.Message, default)
                    .ConfigureAwait(false);
                if (cancelledByThisRun)
                {
                    outcome = OutcomeCancelled;
                    activity?.AddEvent(new ActivityEvent("cancelled"));
                    _logger.LogInformation(
                        "An operator cancelled job execution {ExecutionId} ({JobType}), which ended with an error",
                        executionId,
                        execution.JobType);
                }
            }
        }
        finally
        {
            try
            {
                await heartbeatCts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                await heartbeatPump.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "The heartbeat pump for execution {ExecutionId} ended with an error", executionId);
            }

            _running.TryRemove(executionId, out _);
            CompleteShutdownTracking(executionId);
            jobCts.Dispose();

            JobsTelemetry.ExecutionDuration.Record(
                Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds,
                new KeyValuePair<string, object?>("job.type", execution.JobType),
                new KeyValuePair<string, object?>("outcome", outcome));
        }
    }

    private static string GetTriggerMode(JobExecution execution)
    {
        if (execution.ScheduleTriggerId is not null)
        {
            return "schedule";
        }

        if (execution.EventTriggerId is not null)
        {
            return "event";
        }

        return execution.CreatedByUserId is not null ? "manual" : "system";
    }

    private static async Task<JobFailureTransitionResult> TransitionRunningToFailureAsync(
        IJobExecutionRepository executions,
        ITransactionManager transactionManager,
        IJobRetryPolicy retryPolicy,
        JobExecution failed,
        JobFailurePolicy policy,
        string reason)
    {
        var result = new JobFailureTransitionResult(false, null);
        await transactionManager.ExecuteWithTransactionAsync(
            async transactionToken =>
            {
                var transitioned = await executions
                    .TryMarkRunningFailedAsync(failed.Id, reason, transactionToken)
                    .ConfigureAwait(false);
                if (!transitioned)
                {
                    return;
                }

                if (policy is JobFailurePolicy.Fail ||
                    (policy is JobFailurePolicy.Retry && failed.ExecutionMode is JobExecutionMode.Immediate))
                {
                    result = new(true, null);
                    return;
                }

                var retry = await retryPolicy.BuildRetryAsync(failed, transactionToken).ConfigureAwait(false);
                if (retry is null)
                {
                    result = new(true, null);
                    return;
                }

                await executions.CreateAsync(retry, failed.CreatedByUserId, transactionToken).ConfigureAwait(false);
                result = new(true, retry);
            },
            default).ConfigureAwait(false);

        return result;
    }

    private static async Task<JobFailureTransitionResult> TransitionInterruptedAsync(
        IJobExecutionRepository executions,
        ITransactionManager transactionManager,
        DefaultJobRetryPolicy retryPolicy,
        JobExecution interrupted,
        string reason)
    {
        var result = new JobFailureTransitionResult(false, null);
        await transactionManager.ExecuteWithTransactionAsync(
            async transactionToken =>
            {
                var transitioned = await executions
                    .TryMarkRunningFailedAsync(interrupted.Id, reason, transactionToken)
                    .ConfigureAwait(false);
                if (!transitioned)
                {
                    return;
                }

                var requeue = await retryPolicy
                    .BuildInterruptedRequeueAsync(interrupted, countsAsAttempt: false, transactionToken)
                    .ConfigureAwait(false);
                if (requeue is not null)
                {
                    await executions.CreateAsync(requeue, interrupted.CreatedByUserId, transactionToken)
                        .ConfigureAwait(false);
                }

                result = new(true, requeue);
            },
            default).ConfigureAwait(false);

        return result;
    }

    private void CompleteShutdownTracking(Guid executionId)
    {
        if (_shutdownSignal.Outstanding.TryRemove(executionId, out var completion))
        {
            completion.TrySetResult();
        }
    }

    private async Task<bool> TransitionFailureAsync(
        IJobExecutionRepository executions,
        ITransactionManager transactionManager,
        IJobRetryPolicy retryPolicy,
        JobExecution failed,
        JobFailurePolicy policy,
        string reason)
    {
        var result = await TransitionRunningToFailureAsync(
            executions,
            transactionManager,
            retryPolicy,
            failed,
            policy,
            reason).ConfigureAwait(false);

        if (!result.Transitioned)
        {
            return false;
        }

        if (result.Retry is { } retry)
        {
            JobsTelemetry.RetriesTotal.Add(1, new KeyValuePair<string, object?>("job.type", failed.JobType));
            _logger.LogInformation(
                "The runtime queued {Policy} execution {NextExecutionId} for {ExecutionId} ({JobType}) as attempt " +
                "{Attempt} at {NotBeforeAt:O}",
                policy,
                retry.Id,
                failed.Id,
                failed.JobType,
                retry.Attempt,
                retry.NotBeforeAt);
        }
        else
        {
            await _eventBus.PublishAsync(
                JobEventBuilder.BuildJobExecutionFailedEvent(failed.Id, failed.JobType, reason) with
                {
                    CorrelationId = failed.CorrelationId
                },
                default).ConfigureAwait(false);
        }

        return true;
    }

    private async Task RunHeartbeatPumpAsync(Guid executionId, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_heartbeatInterval, _timeProvider);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            bool owned;
            JobExecution? execution;
            try
            {
                var scope = _scopeFactory.CreateAsyncScope();
                await using var scopeHandle = scope.ConfigureAwait(false);
                var executions = scope.ServiceProvider.GetRequiredService<IJobExecutionRepository>();
                owned = await executions.TouchHeartbeatAsync(executionId, _nodeId, cancellationToken)
                    .ConfigureAwait(false);
                execution = await executions.GetByIdAsync(executionId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "The runtime failed to update heartbeat for execution {ExecutionId}",
                    executionId);
                continue;
            }

            if (owned)
            {
                if (execution?.Status is JobExecutionStatus.CancellationRequested &&
                    _running.TryGetValue(executionId, out var cancelled))
                {
                    cancelled.OperatorCancelled = true;
                    await cancelled.Cts.CancelAsync().ConfigureAwait(false);
                }

                continue;
            }

            _logger.LogWarning(
                "Execution {ExecutionId} is no longer owned by node {NodeId}, so the runtime cancels it",
                executionId,
                _nodeId);
            if (_running.TryGetValue(executionId, out var running))
            {
                running.LeaseLost = true;
                await running.Cts.CancelAsync().ConfigureAwait(false);
            }

            return;
        }
    }

    public async Task<bool> TryCancelAsync(Guid executionId, CancellationToken cancellationToken = default)
    {
        var locallyOwned = _running.TryGetValue(executionId, out var running);
        var scope = _scopeFactory.CreateAsyncScope();
        await using var scopeHandle = scope.ConfigureAwait(false);
        var executions = scope.ServiceProvider.GetRequiredService<IJobExecutionRepository>();
        var cancellation = await executions
            .CancelAsync(executionId, cancellationToken)
            .ConfigureAwait(false);

        if (cancellation is null)
        {
            if (!locallyOwned)
            {
                return false;
            }

            var persisted = await executions.GetByIdAsync(executionId, cancellationToken).ConfigureAwait(false);
            if (persisted?.Status is not JobExecutionStatus.CancellationRequested)
            {
                return false;
            }
        }

        if (cancellation?.CancelledBeforeStart is true)
        {
            return true;
        }

        if (locallyOwned)
        {
            running!.OperatorCancelled = true;
            try
            {
                await running.Cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (cancellation is not null &&
            !string.Equals(cancellation.OwnerNodeId, _nodeId, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(cancellation.OwnerNodeId))
        {
            try
            {
                await _eventBus
                    .PublishAsync(
                        JobEventBuilder.BuildJobCancellationRequestedEvent(executionId, cancellation.OwnerNodeId),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "The runtime failed to signal the cancellation of execution {ExecutionId} owned by node {NodeId}",
                    executionId,
                    cancellation.OwnerNodeId);
            }

            _logger.LogInformation(
                "The runtime recorded a cancellation request for execution {ExecutionId} owned by node {NodeId}",
                executionId,
                cancellation.OwnerNodeId);
        }

        return true;
    }

    public void Dispose()
    {
        _disposing = true;
        foreach (var running in _running.Values)
        {
            try
            {
                running.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _running.Clear();
    }
}
