using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions.Repositories;
using Magpie.Core.Jobs;
using Magpie.Core.Jobs.Downloads;
using Magpie.Models;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Sdk.Integrations;
using Magpie.Sdk.Jobs;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Core.Jobs.Fulfillment;

[TestFixture]
public sealed class DownloadCleanupJobTests
{
    private Mock<IDownloadClientIntegration> _torrentIntegration = null!;
    private Mock<IDownloadClientIntegration> _usenetIntegration = null!;
    private Mock<IDownloadRepository> _downloadRepository = null!;
    private Mock<IProgressReporter> _progress = null!;
    private FakeTimeProvider _timeProvider = null!;
    private IJob _subject = null!;
    private JobContext _jobContext = null!;
    private DateTime _now;

    [SetUp]
    public void SetUp()
    {
        _now = new DateTime(2026, 5, 20, 12, 0, 0, DateTimeKind.Utc);
        _timeProvider = new FakeTimeProvider(new DateTimeOffset(_now, TimeSpan.Zero));

        _torrentIntegration = new Mock<IDownloadClientIntegration>();
        _torrentIntegration.SetupGet(i => i.ProviderType).Returns("torrent-client");
        _torrentIntegration
            .Setup(i => i.RemoveDownloadAsync(
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _usenetIntegration = new Mock<IDownloadClientIntegration>();
        _usenetIntegration.SetupGet(i => i.ProviderType).Returns("usenet-client");
        _usenetIntegration
            .Setup(i => i.RemoveDownloadAsync(
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _downloadRepository = new Mock<IDownloadRepository>();
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _downloadRepository
            .Setup(r => r.ListTransferAttemptsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) =>
            [
                new Download
                {
                    Id = id,
                    ExternalId = "client-transfer",
                    Title = "Release",
                    Status = DownloadStatus.Failed
                }
            ]);
        _downloadRepository
            .Setup(r => r.StampClientRemovedAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _progress = new Mock<IProgressReporter>();
        _subject = new DownloadCleanupJob(
            [_torrentIntegration.Object, _usenetIntegration.Object],
            _downloadRepository.Object,
            NullLogger<DownloadCleanupJob>.Instance,
            _timeProvider,
            _progress.Object);

        _jobContext = new JobContext(
            ExecutionId: Guid.NewGuid(),
            ScheduleTriggerId: null,
            EventTriggerId: null,
            ManualTriggerUserId: null,
            ExecutionMode: JobExecutionMode.Queue,
            Parameters: new Dictionary<string, string>(),
            Event: null);
    }

    [Test]
    public void DefaultTriggers_CleanUpWhenTheHoldChanges_WhenSeeded()
    {
        // Act
        var schedule = DefaultJobTriggerCatalog.ScheduleTriggers.Single(trigger =>
            trigger.JobType == "DownloadCleanup");
        var trigger = DefaultJobTriggerCatalog.EventTriggers.Single(candidate =>
            candidate.JobType == "DownloadCleanup" && candidate.EventFilter.EventName!.Value == "download.updated");

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(schedule.Schedule, Is.EqualTo("0 */6 * * *"));
            Assert.That(
                trigger.EventFilter.EventContext!.Items["download.changedFields"].Value,
                Is.EqualTo("HeldByPolicy"));
        }
    }

    [Test]
    public async Task ExecuteAsync_ReportsTerminalSkip_WhenNoDownloadMatches()
    {
        // Arrange

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _progress.Verify(
                value => value.Report(null, "The cleanup will load matching downloads."),
                Times.Once);
            _progress.Verify(value => value.Report(1, "The cleanup stopped because no download matched."), Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_ReportsExactProgress_WhenEvaluatingDownloads()
    {
        // Arrange
        _downloadRepository
            .Setup(repository => repository.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new DownloadCleanupCandidate
                {
                    DownloadId = Guid.NewGuid(),
                    ExternalId = string.Empty,
                    Title = "first",
                    Status = DownloadStatus.Failed,
                    HeldByPolicy = false,
                    ProviderType = "torrent-client",
                    ClientName = "client",
                    Settings = new Dictionary<string, string>(),
                    CleanupDeleteFiles = false,
                    KeepFailedOnClient = false
                },
                new DownloadCleanupCandidate
                {
                    DownloadId = Guid.NewGuid(),
                    ExternalId = string.Empty,
                    Title = "second",
                    Status = DownloadStatus.Failed,
                    HeldByPolicy = false,
                    ProviderType = "torrent-client",
                    ClientName = "client",
                    Settings = new Dictionary<string, string>(),
                    CleanupDeleteFiles = false,
                    KeepFailedOnClient = false
                }
            ]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _progress.Verify(
                value => value.Report(0, "The cleanup will evaluate 2 downloads."),
                Times.Once);
            _progress.Verify(
                value => value.Report(0.5, "The cleanup will evaluate 2 downloads."),
                Times.Once);
            _progress.Verify(value => value.Report(1, "The download cleanup completed."), Times.Once);
        }
    }

    [TestCase(DownloadStatus.Failed)]
    [TestCase(DownloadStatus.Faulted)]
    public async Task ExecuteAsync_RemovesFailedRow_WhenDefaultFileDeletionApplies(DownloadStatus status)
    {
        // Arrange
        var candidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.NewGuid(),
            ExternalId = Guid.NewGuid().ToString("N"),
            Title = $"download-{Guid.NewGuid():N}",
            Status = status,
            HeldByPolicy = false,
            ProviderType = "torrent-client",
            ClientName = $"client-{Guid.NewGuid():N}",
            Settings = new Dictionary<string, string> { ["host"] = "localhost" },
            CleanupDeleteFiles = true,
            KeepFailedOnClient = false
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _torrentIntegration.Verify(
                i => i.RemoveDownloadAsync(
                    candidate.ExternalId,
                    true,
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _torrentIntegration.Verify(
                i => i.RemoveDownloadAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _downloadRepository.Verify(
                r => r.StampClientRemovedAsync(
                    candidate.DownloadId,
                    candidate.Title,
                    candidate.ClientName,
                    "failed",
                    _now,
                    null,
                    null,
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_PassesDeleteFilesFalse_WhenSettingOff()
    {
        // Arrange
        var candidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.NewGuid(),
            ExternalId = Guid.NewGuid().ToString("N"),
            Title = $"download-{Guid.NewGuid():N}",
            Status = DownloadStatus.Failed,
            HeldByPolicy = false,
            ProviderType = "torrent-client",
            ClientName = $"client-{Guid.NewGuid():N}",
            Settings = new Dictionary<string, string> { ["host"] = "localhost" },
            CleanupDeleteFiles = false,
            KeepFailedOnClient = false
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _torrentIntegration.Verify(
                i => i.RemoveDownloadAsync(
                    It.IsAny<string>(),
                    false,
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _torrentIntegration.Verify(
                i => i.RemoveDownloadAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [TestCase(DownloadStatus.Failed)]
    [TestCase(DownloadStatus.Faulted)]
    public async Task ExecuteAsync_LeavesFailedRow_WhenKeepFailedEscapeHatchOn(DownloadStatus status)
    {
        // Arrange
        var candidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.NewGuid(),
            ExternalId = Guid.NewGuid().ToString("N"),
            Title = $"download-{Guid.NewGuid():N}",
            Status = status,
            HeldByPolicy = false,
            ProviderType = "torrent-client",
            ClientName = $"client-{Guid.NewGuid():N}",
            Settings = new Dictionary<string, string> { ["host"] = "localhost" },
            CleanupDeleteFiles = true,
            KeepFailedOnClient = true
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _torrentIntegration.Verify(
                i => i.RemoveDownloadAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            _downloadRepository.Verify(
                r => r.StampClientRemovedAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<DateTime>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task ExecuteAsync_AppliesEachClientsOwnCleanupSettings_WhenTheClientsDiffer()
    {
        // Arrange
        var keepCandidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.NewGuid(),
            ExternalId = Guid.NewGuid().ToString("N"),
            Title = $"download-{Guid.NewGuid():N}",
            Status = DownloadStatus.Failed,
            HeldByPolicy = false,
            ProviderType = "torrent-client",
            ClientName = $"client-{Guid.NewGuid():N}",
            Settings = new Dictionary<string, string> { ["host"] = "localhost" },
            CleanupDeleteFiles = true,
            KeepFailedOnClient = true
        };
        var removeCandidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.NewGuid(),
            ExternalId = Guid.NewGuid().ToString("N"),
            Title = $"download-{Guid.NewGuid():N}",
            Status = DownloadStatus.Failed,
            HeldByPolicy = false,
            ProviderType = "torrent-client",
            ClientName = $"client-{Guid.NewGuid():N}",
            Settings = new Dictionary<string, string> { ["host"] = "localhost" },
            CleanupDeleteFiles = true,
            KeepFailedOnClient = false
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([keepCandidate, removeCandidate]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _downloadRepository.Verify(
                r => r.StampClientRemovedAsync(
                    keepCandidate.DownloadId,
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<DateTime>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            _downloadRepository.Verify(
                r => r.StampClientRemovedAsync(
                    removeCandidate.DownloadId,
                    removeCandidate.Title,
                    removeCandidate.ClientName,
                    "failed",
                    _now,
                    null,
                    null,
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _torrentIntegration.Verify(
                i => i.RemoveDownloadAsync(
                    removeCandidate.ExternalId,
                    It.IsAny<bool>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _torrentIntegration.Verify(
                i => i.RemoveDownloadAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_RemovesImportedUsenetRow_WhenTheImportedDownloadUsesUsenet()
    {
        // Arrange
        var candidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.NewGuid(),
            ExternalId = Guid.NewGuid().ToString("N"),
            Title = $"download-{Guid.NewGuid():N}",
            Status = DownloadStatus.Imported,
            HeldByPolicy = false,
            ProviderType = "usenet-client",
            ClientName = $"client-{Guid.NewGuid():N}",
            Settings = new Dictionary<string, string> { ["host"] = "localhost" },
            CleanupDeleteFiles = true,
            KeepFailedOnClient = false
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _usenetIntegration.Verify(
                i => i.RemoveDownloadAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _downloadRepository.Verify(
                r => r.StampClientRemovedAsync(
                    candidate.DownloadId,
                    candidate.Title,
                    candidate.ClientName,
                    "client-released",
                    _now,
                    null,
                    null,
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_WaitsOnImportedDownload_WhenTheClientStillHoldsTheDownload()
    {
        // Arrange
        var candidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.NewGuid(),
            ExternalId = Guid.NewGuid().ToString("N"),
            Title = $"download-{Guid.NewGuid():N}",
            Status = DownloadStatus.Imported,
            HeldByPolicy = true,
            ProviderType = "torrent-client",
            ClientName = $"client-{Guid.NewGuid():N}",
            Settings = new Dictionary<string, string> { ["host"] = "localhost" },
            CleanupDeleteFiles = true,
            KeepFailedOnClient = false
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        _downloadRepository.Verify(
            r => r.StampClientRemovedAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);

        var released = candidate with { HeldByPolicy = false };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([released]);

        await _subject.ExecuteAsync(_jobContext with { ExecutionId = Guid.NewGuid() }).ConfigureAwait(false);

        using (Assert.EnterMultipleScope())
        {
            _downloadRepository.Verify(
                r => r.StampClientRemovedAsync(
                    released.DownloadId,
                    released.Title,
                    released.ClientName,
                    "client-released",
                    _now,
                    null,
                    null,
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _torrentIntegration.Verify(
                i => i.RemoveDownloadAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_SkipsImportedHeldDownload_WhenTheExternalIdIsMissing()
    {
        // Arrange
        var candidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.NewGuid(),
            ExternalId = string.Empty,
            Title = $"download-{Guid.NewGuid():N}",
            Status = DownloadStatus.Imported,
            HeldByPolicy = true,
            ProviderType = "torrent-client",
            ClientName = $"client-{Guid.NewGuid():N}",
            Settings = new Dictionary<string, string> { ["host"] = "localhost" },
            CleanupDeleteFiles = true,
            KeepFailedOnClient = false
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _torrentIntegration.Verify(
                i => i.RemoveDownloadAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            _downloadRepository.Verify(
                r => r.StampClientRemovedAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<DateTime>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task ExecuteAsync_RemovesImportedDownload_WhenHonorClientHoldPolicyOff()
    {
        // Arrange
        var candidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.NewGuid(),
            ExternalId = Guid.NewGuid().ToString("N"),
            Title = $"download-{Guid.NewGuid():N}",
            Status = DownloadStatus.Imported,
            HeldByPolicy = true,
            ProviderType = "torrent-client",
            ClientName = $"client-{Guid.NewGuid():N}",
            Settings = new Dictionary<string, string>
            {
                ["host"] = "localhost",
                [DownloadClientSettingsKeys.HonorClientHoldPolicy] = "false"
            },
            CleanupDeleteFiles = true,
            KeepFailedOnClient = false
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        _downloadRepository.Verify(
            r => r.StampClientRemovedAsync(
                candidate.DownloadId,
                candidate.Title,
                candidate.ClientName,
                "hold-policy-ignored",
                _now,
                null,
                null,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_KeepsTheTransfer_WhenTheCandidateDisappearsBeforeCleanup()
    {
        // Arrange
        var candidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.Parse("87c2ffc2-bed5-412b-a1ae-20becf798c03"),
            ExternalId = "shared-transfer",
            Title = "Release",
            Status = DownloadStatus.Failed,
            HeldByPolicy = false,
            ProviderType = "torrent-client",
            ClientName = "client",
            Settings = new Dictionary<string, string>(),
            CleanupDeleteFiles = true,
            KeepFailedOnClient = false
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);
        _downloadRepository
            .Setup(r => r.ListTransferAttemptsAsync(candidate.DownloadId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        _torrentIntegration.Verify(
            integration => integration.RemoveDownloadAsync(
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [TestCase(DownloadStatus.Imported, DownloadStatus.Downloaded, false)]
    [TestCase(DownloadStatus.Imported, DownloadStatus.Importing, false)]
    [TestCase(DownloadStatus.Faulted, DownloadStatus.Downloaded, false)]
    [TestCase(DownloadStatus.Faulted, DownloadStatus.Imported, true)]
    [TestCase(DownloadStatus.Imported, DownloadStatus.Failed, false, true)]
    [TestCase(DownloadStatus.Faulted, DownloadStatus.Faulted, false, true)]
    [TestCase(DownloadStatus.Faulted, DownloadStatus.Imported, false, true)]
    public async Task ExecuteAsync_KeepsTheTransfer_WhenAnotherAttemptOfItStillNeedsIt(
        DownloadStatus candidateStatus,
        DownloadStatus attemptStatus,
        bool attemptHeld,
        bool hasRecovery = false)
    {
        // Arrange
        var candidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.Parse("87c2ffc2-bed5-412b-a1ae-20becf798c03"),
            ExternalId = "shared-transfer",
            Title = "Release",
            Status = candidateStatus,
            HeldByPolicy = false,
            ProviderType = "torrent-client",
            ClientName = "client",
            Settings = new Dictionary<string, string>(),
            CleanupDeleteFiles = true,
            KeepFailedOnClient = false
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);
        _downloadRepository
            .Setup(r => r.ListTransferAttemptsAsync(candidate.DownloadId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new Download
                {
                    Id = Guid.Parse("87c2ffc2-bed5-412b-a1ae-20becf798c03"),
                    ExternalId = "shared-transfer",
                    Title = "Release",
                    Status = candidateStatus
                },
                new Download
                {
                    Id = Guid.Parse("46e78af8-cb00-406b-9664-538f8938a6eb"),
                    ExternalId = "shared-transfer",
                    Title = "Release",
                    Status = attemptStatus,
                    HeldByPolicy = attemptHeld,
                    ImportRecoveryState = hasRecovery ? "retained-recovery" : null
                }
            ]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _torrentIntegration.Verify(
                i => i.RemoveDownloadAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            _downloadRepository.Verify(
                r => r.StampClientRemovedAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<DateTime>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [TestCase(DownloadStatus.Cancelled, false, "true", "client-released")]
    [TestCase(DownloadStatus.Cancelled, true, "true", "client-released")]
    [TestCase(DownloadStatus.Faulted, true, "true", "client-released")]
    [TestCase(DownloadStatus.Imported, true, "false", "hold-policy-ignored")]
    [TestCase(DownloadStatus.Faulted, false, "true", "no-client-entry", false)]
    public async Task ExecuteAsync_StampsEveryAttemptOfTheTransfer_WhenNoAttemptStillNeedsIt(
        DownloadStatus attemptStatus,
        bool attemptHeld,
        string honorClientHoldPolicy,
        string trigger,
        bool removed = true)
    {
        // Arrange
        _torrentIntegration.SetupGet(i => i.ReportsMissingDownloads).Returns(true);
        _torrentIntegration
            .Setup(i => i.RemoveDownloadAsync(
                "shared-transfer",
                true,
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(removed);
        var candidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.Parse("d10a1108-c630-4c8b-99d3-483eea6b5918"),
            ExternalId = "shared-transfer",
            Title = "Manual grab",
            Status = DownloadStatus.Imported,
            HeldByPolicy = false,
            ProviderType = "torrent-client",
            ClientName = "client",
            Settings = new Dictionary<string, string>
            {
                [DownloadClientSettingsKeys.HonorClientHoldPolicy] = honorClientHoldPolicy
            },
            CleanupDeleteFiles = true,
            KeepFailedOnClient = false
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);
        _downloadRepository
            .Setup(r => r.ListTransferAttemptsAsync(candidate.DownloadId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new Download
                {
                    Id = Guid.Parse("d10a1108-c630-4c8b-99d3-483eea6b5918"),
                    ExternalId = "shared-transfer",
                    Title = "Manual grab",
                    Status = DownloadStatus.Imported
                },
                new Download
                {
                    Id = Guid.Parse("325a0fb2-29e8-4515-8c61-bf16ea966aed"),
                    ExternalId = "shared-transfer",
                    Title = "Shotgun alias",
                    Status = attemptStatus,
                    HeldByPolicy = attemptHeld
                }
            ]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _torrentIntegration.Verify(
                i => i.RemoveDownloadAsync(
                    "shared-transfer",
                    true,
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _downloadRepository.Verify(
                r => r.StampClientRemovedAsync(
                    Guid.Parse("d10a1108-c630-4c8b-99d3-483eea6b5918"),
                    "Manual grab",
                    "client",
                    trigger,
                    _now,
                    null,
                    null,
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _downloadRepository.Verify(
                r => r.StampClientRemovedAsync(
                    Guid.Parse("325a0fb2-29e8-4515-8c61-bf16ea966aed"),
                    "Shotgun alias",
                    "client",
                    trigger,
                    _now,
                    null,
                    null,
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_LeavesRowUnstampedAndRetriesNextCleanup_WhenClientFails()
    {
        // Arrange
        var candidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.NewGuid(),
            ExternalId = Guid.NewGuid().ToString("N"),
            Title = $"download-{Guid.NewGuid():N}",
            Status = DownloadStatus.Failed,
            HeldByPolicy = false,
            ProviderType = "torrent-client",
            ClientName = $"client-{Guid.NewGuid():N}",
            Settings = new Dictionary<string, string> { ["host"] = "localhost" },
            CleanupDeleteFiles = true,
            KeepFailedOnClient = false
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);
        var removeResult = false;
        _torrentIntegration
            .Setup(i => i.RemoveDownloadAsync(
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(removeResult));

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        _downloadRepository.Verify(
            r => r.StampClientRemovedAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);

        removeResult = true;

        await _subject.ExecuteAsync(_jobContext with { ExecutionId = Guid.NewGuid() }).ConfigureAwait(false);

        using (Assert.EnterMultipleScope())
        {
            _downloadRepository.Verify(
                r => r.StampClientRemovedAsync(
                    candidate.DownloadId,
                    candidate.Title,
                    candidate.ClientName,
                    "failed",
                    _now,
                    null,
                    null,
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _torrentIntegration.Verify(
                i => i.RemoveDownloadAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Exactly(2));
        }
    }

    [Test]
    public async Task ExecuteAsync_LeavesRowUnstamped_WhenClientThrows()
    {
        // Arrange
        var candidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.NewGuid(),
            ExternalId = Guid.NewGuid().ToString("N"),
            Title = $"download-{Guid.NewGuid():N}",
            Status = DownloadStatus.Failed,
            HeldByPolicy = false,
            ProviderType = "torrent-client",
            ClientName = $"client-{Guid.NewGuid():N}",
            Settings = new Dictionary<string, string> { ["host"] = "localhost" },
            CleanupDeleteFiles = true,
            KeepFailedOnClient = false
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);
        _torrentIntegration
            .Setup(i => i.RemoveDownloadAsync(
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Remove failed"));

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        _downloadRepository.Verify(
            r => r.StampClientRemovedAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task ExecuteAsync_LeavesRowUnstamped_WhenClientSettingsCannotBeRead()
    {
        // Arrange
        var candidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.NewGuid(),
            ExternalId = Guid.NewGuid().ToString("N"),
            Title = $"download-{Guid.NewGuid():N}",
            Status = DownloadStatus.Failed,
            HeldByPolicy = false,
            ProviderType = "torrent-client",
            ClientName = $"client-{Guid.NewGuid():N}",
            Settings = null,
            CleanupDeleteFiles = true,
            KeepFailedOnClient = false
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _torrentIntegration.Verify(
                i => i.RemoveDownloadAsync(
                    It.IsAny<string>(),
                    It.IsAny<bool>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            _downloadRepository.Verify(
                r => r.StampClientRemovedAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<DateTime>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task ExecuteAsync_DoesNotDeleteDownloadRow_WhenCleanupCompletes()
    {
        // Arrange
        var candidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.NewGuid(),
            ExternalId = Guid.NewGuid().ToString("N"),
            Title = $"download-{Guid.NewGuid():N}",
            Status = DownloadStatus.Failed,
            HeldByPolicy = false,
            ProviderType = "torrent-client",
            ClientName = $"client-{Guid.NewGuid():N}",
            Settings = new Dictionary<string, string> { ["host"] = "localhost" },
            CleanupDeleteFiles = true,
            KeepFailedOnClient = false
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _downloadRepository.Verify(
                r => r.StampClientRemovedAsync(
                    candidate.DownloadId,
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<DateTime>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _downloadRepository.Verify(
                r => r.DeleteAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task ExecuteAsync_PassesUserAndCorrelation_WhenMarkingClientRemoval()
    {
        // Arrange
        var candidate = new DownloadCleanupCandidate
        {
            DownloadId = Guid.NewGuid(),
            ExternalId = Guid.NewGuid().ToString("N"),
            Title = $"download-{Guid.NewGuid():N}",
            Status = DownloadStatus.Failed,
            HeldByPolicy = false,
            ProviderType = "torrent-client",
            ClientName = $"client-{Guid.NewGuid():N}",
            Settings = new Dictionary<string, string> { ["host"] = "localhost" },
            CleanupDeleteFiles = true,
            KeepFailedOnClient = false
        };
        _downloadRepository
            .Setup(r => r.ListCleanupCandidatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([candidate]);
        var userId = Guid.NewGuid();
        var correlationId = Guid.NewGuid();
        var context = _jobContext with
        {
            ManualTriggerUserId = userId,
            CorrelationId = correlationId
        };

        // Act
        await _subject.ExecuteAsync(context).ConfigureAwait(false);

        // Assert
        _downloadRepository.Verify(
            r => r.StampClientRemovedAsync(
                candidate.DownloadId,
                candidate.Title,
                candidate.ClientName,
                "failed",
                _now,
                userId,
                correlationId,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }
}
