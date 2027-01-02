using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Magpie.Core.Events;
using Magpie.Core.Jobs.Runtime;
using Magpie.Models;
using Magpie.Sdk.Jobs;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Logging.Abstractions;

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
    private JobCancellationBackgroundService _subject = null!;

    [SetUp]
    public async Task SetUp()
    {
        _events = Channel.CreateUnbounded<MagpieEvent>();
        _cancelled = [];
        _listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _cancelReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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
            eventBus.Object,
            NullLogger<JobCancellationBackgroundService>.Instance,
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
}
