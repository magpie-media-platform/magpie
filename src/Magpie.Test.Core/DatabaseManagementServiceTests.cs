using System;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions;
using Magpie.Abstractions.Database;
using Magpie.Abstractions.Repositories;
using Magpie.Core;
using Magpie.Models;
using Magpie.Models.Data;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Core;

[TestFixture]
public sealed class DatabaseManagementServiceTests
{
    [Test]
    public async Task DeleteBackupAsync_WritesAuditRecordWithCaller_WhenProviderDeletesBackup()
    {
        // Arrange
        var callerUserId = Guid.Parse("2b1c9d54-3f77-4a0b-9c1e-6d5f8a2b7c31");
        var provider = new Mock<IDatabaseManagementProvider>();
        var recoverable = provider.As<IRecoverableDatabaseManagementProvider>();
        recoverable
            .Setup(candidate => candidate.DeleteBackupAsync("backup-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var eventBus = new Mock<IEventBus>();
        eventBus
            .Setup(bus => bus.PublishAsync(It.IsAny<MagpieEvent>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var auditRecords = new Mock<IAuditRecordRepository>();
        var subject = new DatabaseManagementService(
            provider.Object,
            Mock.Of<IMagpieSystem>(),
            auditRecords.Object,
            eventBus.Object,
            TimeProvider.System);

        // Act
        var deleted = await subject.DeleteBackupAsync("backup-1", callerUserId).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deleted, Is.True);
            auditRecords.Verify(
                repository => repository.CreateAsync(
                    It.Is<AuditRecord>(record =>
                        record.Category == "System" &&
                        record.Operation == "BackupDeleted" &&
                        record.EntityId == "backup-1" &&
                        record.UserId == callerUserId),
                    It.IsAny<CancellationToken>()),
                Times.Once);
            eventBus.Verify(
                bus => bus.PublishAsync(
                    It.Is<MagpieEvent>(magpieEvent =>
                        magpieEvent.Name == "backup.deleted" &&
                        magpieEvent.Context["backup.id"] == "backup-1"),
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [Test]
    public async Task DeleteBackupAsync_DoesNotPublish_WhenProviderDoesNotDeleteBackup()
    {
        // Arrange
        var provider = new Mock<IDatabaseManagementProvider>();
        provider.As<IRecoverableDatabaseManagementProvider>()
            .Setup(candidate => candidate.DeleteBackupAsync("backup-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        var eventBus = new Mock<IEventBus>();
        eventBus
            .Setup(bus => bus.PublishAsync(It.IsAny<MagpieEvent>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var subject = new DatabaseManagementService(
            provider.Object,
            Mock.Of<IMagpieSystem>(),
            Mock.Of<IAuditRecordRepository>(),
            eventBus.Object,
            TimeProvider.System);

        // Act
        var deleted = await subject.DeleteBackupAsync("backup-1", Guid.NewGuid()).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deleted, Is.False);
            eventBus.Verify(
                bus => bus.PublishAsync(It.IsAny<MagpieEvent>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task GetInfo_ReportsDeniedReasons_WhenProviderDeniesRestoreAndDelete()
    {
        // Arrange
        var provider = new Mock<IDatabaseManagementProvider>();
        provider.Setup(candidate => candidate.Provider).Returns("MSSQL");
        var recoverable = provider.As<IRecoverableDatabaseManagementProvider>();
        recoverable
            .Setup(candidate => candidate.GetBackupDeniedReasonAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        recoverable
            .Setup(candidate => candidate.GetRestoreDeniedReasonAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("Restore needs the database owner, dbcreator or sysadmin role on SQL Server");
        recoverable
            .Setup(candidate => candidate.GetDeleteDeniedReasonAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync("Delete needs the sysadmin role on SQL Server");
        var subject = new DatabaseManagementService(
            provider.Object,
            Mock.Of<IMagpieSystem>(),
            Mock.Of<IAuditRecordRepository>(),
            Mock.Of<IEventBus>(),
            TimeProvider.System);

        // Act
        var info = await subject.GetInfo().ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(info.BackupRestoreSupported, Is.True);
            Assert.That(info.BackupDeniedReason, Is.Null);
            Assert.That(
                info.RestoreDeniedReason,
                Is.EqualTo("Restore needs the database owner, dbcreator or sysadmin role on SQL Server"));
            Assert.That(info.DeleteDeniedReason, Is.EqualTo("Delete needs the sysadmin role on SQL Server"));
        }
    }

    [Test]
    public void RestoreBackupAsync_ThrowsWithoutStaging_WhenRestartIsNotSupported()
    {
        // Arrange
        var provider = new Mock<IDatabaseManagementProvider>();
        var recoverable = provider.As<IRecoverableDatabaseManagementProvider>();
        var system = new MagpieSystem(
            new HostStatusInfo(),
            new MagpieHostEnvironment("node", false, false, "", "", "", "", DateTime.UtcNow),
            Mock.Of<IHostApplicationLifetime>(),
            Mock.Of<IAuditRecordRepository>(),
            TimeProvider.System,
            NullLogger<MagpieSystem>.Instance);
        var subject = new DatabaseManagementService(
            provider.Object,
            system,
            Mock.Of<IAuditRecordRepository>(),
            Mock.Of<IEventBus>(),
            TimeProvider.System);

        // Act
        var exception = Assert.ThrowsAsync<MagpieShutdownException>(
            () => subject.RestoreBackupAsync("backup-1", Guid.NewGuid()));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Is.EqualTo("The host is not supervised."));
            recoverable.Verify(
                candidate => candidate.StageRestoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RestoreBackupAsync_OnlyStagesTheAcceptedRequest_WhenAnotherScopeOverlaps(bool duringAudit)
    {
        // Arrange
        var status = new HostStatusInfo { Mode = HostMode.Sentinel };
        var lifetime = new Mock<IHostApplicationLifetime>();
        var audit = new Mock<IAuditRecordRepository>();
        var staged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var audited = new TaskCompletionSource<AuditRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        var user = Guid.NewGuid();
        var provider = new Mock<IRecoverableDatabaseManagementProvider>();
        provider.Setup(p => p.StageRestoreAsync("accepted", It.IsAny<CancellationToken>())).Returns(staged.Task);
        provider.Setup(p => p.StageRestoreAsync("rejected", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        audit.Setup(repository => repository.CreateAsync(
            It.Is<AuditRecord>(record => record.UserId == user && record.Operation == "Restart"),
            It.IsAny<CancellationToken>())).Returns(audited.Task);
        var firstSystem = new MagpieSystem(
            status,
            new MagpieHostEnvironment("node", false, true, "", "", "", "", DateTime.UtcNow),
            lifetime.Object,
            audit.Object,
            TimeProvider.System,
            NullLogger<MagpieSystem>.Instance);
        var secondSystem = new MagpieSystem(
            status,
            new MagpieHostEnvironment("node", false, true, "", "", "", "", DateTime.UtcNow),
            lifetime.Object,
            audit.Object,
            TimeProvider.System,
            NullLogger<MagpieSystem>.Instance);
        var first = new DatabaseManagementService(
            provider.Object, firstSystem, audit.Object, Mock.Of<IEventBus>(), TimeProvider.System);
        var second = new DatabaseManagementService(
            provider.Object, secondSystem, audit.Object, Mock.Of<IEventBus>(), TimeProvider.System);

        if (duringAudit)
        {
            staged.SetResult(true);
        }

        // Act
        var accepted = first.RestoreBackupAsync("accepted", user);
        var completedEarly = accepted.IsCompleted;
        var overlapping = second.RestoreBackupAsync("rejected", Guid.NewGuid());
        var shutdown = secondSystem.RequestShutdownAsync(null);
        staged.TrySetResult(true);
        audited.SetResult(new AuditRecord { Category = "System", Operation = "Restart" });
        var restarted = await accepted.ConfigureAwait(false);
        var late = second.RestoreBackupAsync("rejected", user);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(completedEarly, Is.False);
            Assert.That(restarted, Is.True);
            Assert.ThrowsAsync<MagpieShutdownException>(() => overlapping);
            Assert.ThrowsAsync<MagpieShutdownException>(() => shutdown);
            Assert.ThrowsAsync<MagpieShutdownException>(() => late);
            provider.Verify(p => p.StageRestoreAsync("accepted", It.IsAny<CancellationToken>()), Times.Once);
            provider.Verify(p => p.StageRestoreAsync("rejected", It.IsAny<CancellationToken>()), Times.Never);
            lifetime.Verify(host => host.StopApplication(), Times.Once);
            Assert.That(status.ShutdownExitCode, Is.EqualTo(MagpieExitCodes.Restart));
        }
    }

    [Test]
    public async Task RestoreBackupAsync_DoesNotStage_WhenShutdownWasAlreadyAccepted()
    {
        // Arrange
        var status = new HostStatusInfo { Mode = HostMode.Sentinel };
        var system = new MagpieSystem(
            status,
            new MagpieHostEnvironment("node", false, true, "", "", "", "", DateTime.UtcNow),
            Mock.Of<IHostApplicationLifetime>(),
            Mock.Of<IAuditRecordRepository>(),
            TimeProvider.System,
            NullLogger<MagpieSystem>.Instance);
        await system.RequestShutdownAsync(null).ConfigureAwait(false);
        var provider = new Mock<IRecoverableDatabaseManagementProvider>();
        var subject = new DatabaseManagementService(
            provider.Object, system, Mock.Of<IAuditRecordRepository>(), Mock.Of<IEventBus>(),
            TimeProvider.System);

        // Act
        Assert.ThrowsAsync<MagpieShutdownException>(() => subject.RestoreBackupAsync("backup", Guid.NewGuid()));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            provider.Verify(
                p => p.StageRestoreAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
                Times.Never);
            Assert.That(status.ShutdownExitCode, Is.EqualTo(MagpieExitCodes.Shutdown));
        }
    }

    [Test]
    public async Task RestoreBackupAsync_ReleasesTheRestart_WhenPreparationDoesNotCommit()
    {
        // Arrange
        var provider = new Mock<IRecoverableDatabaseManagementProvider>();
        provider.SetupSequence(p => p.StageRestoreAsync("backup", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false)
            .ThrowsAsync(new MagpieException("Restore denied."))
            .ThrowsAsync(new OperationCanceledException())
            .ReturnsAsync(true);
        var status = new HostStatusInfo { Mode = HostMode.Sentinel };
        var lifetime = new Mock<IHostApplicationLifetime>();
        var audit = new Mock<IAuditRecordRepository>();
        var system = new MagpieSystem(
            status,
            new MagpieHostEnvironment("node", false, true, "", "", "", "", DateTime.UtcNow),
            lifetime.Object,
            audit.Object,
            TimeProvider.System,
            NullLogger<MagpieSystem>.Instance);
        var subject = new DatabaseManagementService(
            provider.Object, system, audit.Object, Mock.Of<IEventBus>(), TimeProvider.System);

        // Act
        var declined = await subject.RestoreBackupAsync("backup", Guid.NewGuid()).ConfigureAwait(false);
        Assert.ThrowsAsync<MagpieException>(() => subject.RestoreBackupAsync("backup", Guid.NewGuid()));
        Assert.ThrowsAsync<OperationCanceledException>(() => subject.RestoreBackupAsync("backup", Guid.NewGuid()));
        var requestedAfterFailures = status.IsShutdownRequested;
        var stopsAfterFailures = lifetime.Invocations.Count;
        var auditsAfterFailures = audit.Invocations.Count;
        var accepted = await subject.RestoreBackupAsync("backup", Guid.NewGuid()).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(declined, Is.False);
            Assert.That(requestedAfterFailures, Is.False);
            Assert.That(stopsAfterFailures, Is.Zero);
            Assert.That(auditsAfterFailures, Is.Zero);
            Assert.That(accepted, Is.True);
            Assert.That(status.IsShutdownRequested, Is.True);
            lifetime.Verify(host => host.StopApplication(), Times.Once);
        }
    }
}
