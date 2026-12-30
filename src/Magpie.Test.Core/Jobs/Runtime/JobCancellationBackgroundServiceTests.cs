using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Magpie.Abstractions.Repositories;
using Magpie.Core.Events;
using Magpie.Core.Jobs.Runtime;
using Magpie.Models;
using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Paging;
using Magpie.Sdk.Jobs;
using Magpie.Sdk.Services;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Core.Jobs.Runtime;

[TestFixture]
public sealed class JobCancellationBackgroundServiceTests
{
    private const string NodeId = "node-a";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private Channel<MagpieEvent> _events = null!;
    private List<Guid> _cancelled = null!;
    private TaskCompletionSource _listening = null!;
    private TaskCompletionSource _cancelReceived = null!;
    private Mock<IJobExecutionRepository> _executions = null!;
    private JobShutdownSignal _shutdownSignal = null!;
    private FakeTimeProvider _time = null!;
    private JobCancellationBackgroundService _subject = null!;

    [SetUp]
    public async Task SetUp()
    {
        _events = Channel.CreateUnbounded<MagpieEvent>();
        _cancelled = [];
        _listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _cancelReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _time = new FakeTimeProvider();
        var listener = new Mock<IEventListener>();
        listener.Setup(value => value.ReadAllAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken token) => _events.Reader.ReadAllAsync(token));
        var eventBus = new Mock<IEventBus>();
        eventBus.Setup(bus => bus.CreateListener("job.cancellation.requested", false, It.IsAny<string>()))
            .Callback(() => _listening.TrySetResult())
            .Returns(listener.Object);
        var runtime = new Mock<IJobRuntime>();
        runtime.Setup(value => value.TryCancelAsync(Capture.In(_cancelled), It.IsAny<CancellationToken>()))
            .Callback(() => _cancelReceived.TrySetResult())
            .ReturnsAsync(true);
        _executions = new Mock<IJobExecutionRepository> { CallBase = true };
        var services = new Mock<IServiceProvider>();
        services.Setup(provider => provider.GetService(typeof(IJobExecutionRepository))).Returns(_executions.Object);
        var scope = Mock.Of<IServiceScope>(value => value.ServiceProvider == services.Object);
        _shutdownSignal = new JobShutdownSignal(Mock.Of<IHostApplicationLifetime>());
        var migration = new DatabaseMigrationState();
        migration.RecordSchemaCheck([]);
        migration.Complete();
        _subject = new JobCancellationBackgroundService(
            runtime.Object,
            new MagpieHostEnvironment(
                NodeId,
                IsClustered: true,
                IsSupervised: false,
                SystemRoot: string.Empty,
                ExtensionsRoot: string.Empty,
                ConfigRoot: string.Empty,
                DataRoot: string.Empty,
                StartedAt: DateTime.UtcNow),
            Mock.Of<IServiceScopeFactory>(factory => factory.CreateScope() == scope),
            eventBus.Object,
            _shutdownSignal,
            NullLogger<JobCancellationBackgroundService>.Instance,
            _time,
            migration);
        await _subject.StartAsync(CancellationToken.None).ConfigureAwait(false);
        await _listening.Task.WaitAsync(Timeout).ConfigureAwait(false);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _subject.StopAsync(CancellationToken.None).ConfigureAwait(false);
        _subject.Dispose();
    }

    [Test]
    public async Task ExecuteAsync_CancelsOnlyTheJobsOfThisNode_WhenCancellationEventsArrive()
    {
        // Arrange
        var remoteId = Guid.NewGuid();
        var localId = Guid.NewGuid();

        // Act
        _events.Writer.TryWrite(JobEventBuilder.BuildJobCancellationRequestedEvent(remoteId, "node-b"));
        _events.Writer.TryWrite(JobEventBuilder.BuildJobCancellationRequestedEvent(localId, NodeId));
        await _cancelReceived.Task.WaitAsync(Timeout).ConfigureAwait(false);

        // Assert
        Assert.That(_cancelled, Is.EqualTo([localId]));
    }

    [Test]
    public async Task ExecuteAsync_CancelsARunningJob_WhenTheCancellationEventWasMissed()
    {
        // Arrange
        var executionId = Guid.NewGuid();
        _shutdownSignal.Outstanding[executionId] = new TaskCompletionSource();
        _executions.Setup(repository => repository.QueryAsync(
                It.Is<JobExecutionQuery>(query =>
                    query.NodeId == NodeId && query.Status == JobExecutionStatus.CancellationRequested),
                It.IsAny<PagingParameter>(),
                It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<JobExecution>
            {
                Items = [new JobExecution { Id = executionId, JobType = "test" }],
                TotalItems = 1
            });

        // Act
        _time.Advance(TimeSpan.FromSeconds(1));
        await _cancelReceived.Task.WaitAsync(Timeout).ConfigureAwait(false);

        // Assert
        Assert.That(_cancelled, Is.EqualTo([executionId]));
    }
}
