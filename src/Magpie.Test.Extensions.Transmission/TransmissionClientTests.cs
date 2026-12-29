using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Transmission;
using Magpie.Models;
using Magpie.Models.Enums;
using Magpie.Torrents;

using Microsoft.Extensions.Time.Testing;

using MonoTorrent;

using Moq;

using NUnit.Framework;

using RichardSzalay.MockHttp;

namespace Magpie.Test.Extensions.Transmission;

[TestFixture]
public class TransmissionClientTests
{
    private const string Endpoint = "http://localhost:9091/transmission/rpc";
    private const string Hash = "abcdef0123456789abcdef0123456789abcdef01";
    private const string Magnet = $"magnet:?xt=urn:btih:{Hash}";

    private const string Torrent = """
        {"result":"success","arguments":{"torrents":[
            {"hashString":"abcdef0123456789abcdef0123456789abcdef01","status":6,
             "files":[{"name":"Movie_ Part Two/a.mkv"},{"name":"Movie_ Part Two/b.srt"}],
             "downloadDir":"/downloads","percentDone":1,"sizeWhenDone":1073741824,
             "leftUntilDone":0,"error":0,"errorString":""}
        ]}}
        """;

    private static readonly TorrentPayload MagnetPayload = new(Magnet, true, MagnetLink.Parse(Magnet).InfoHashes);

    private static readonly TransmissionSettings Settings = TransmissionSettings.Parse(
        new Dictionary<string, string>
        {
            ["host"] = Endpoint,
            ["username"] = "admin",
            ["password"] = "secret",
            ["paused"] = "true",
            ["downloadDirectory"] = "/media"
        });

    private MockHttpMessageHandler _handler = null!;
    private HttpClient _httpClient = null!;
    private TransmissionClient _client = null!;

    [SetUp]
    public void SetUp()
    {
        _handler = new MockHttpMessageHandler();
        _httpClient = new HttpClient(_handler);
        var clock = new FakeTimeProvider();
        var timeProvider = new Mock<TimeProvider>();
        timeProvider.Setup(time => time.CreateTimer(
                It.IsAny<TimerCallback>(),
                It.IsAny<object?>(),
                It.IsAny<TimeSpan>(),
                It.IsAny<TimeSpan>()))
            .Returns((TimerCallback callback, object? state, TimeSpan _, TimeSpan period) =>
                clock.CreateTimer(callback, state, TimeSpan.Zero, period));
        _client = new TransmissionClient(_httpClient, timeProvider.Object);
    }

    [TearDown]
    public void TearDown()
    {
        _httpClient.Dispose();
        _handler.Dispose();
    }

    [Test]
    public async Task GetVersionAsync_SendsCredentialsAndSessionId_WhenChallenged()
    {
        // Arrange
        var challenge = new HttpResponseMessage(HttpStatusCode.Conflict);
        challenge.Headers.Add("X-Transmission-Session-Id", "session");
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithHeaders("Authorization", "Basic YWRtaW46c2VjcmV0")
            .WithPartialContent("session-get")
            .Respond(_ => challenge);
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithHeaders("Authorization", "Basic YWRtaW46c2VjcmV0")
            .WithHeaders("X-Transmission-Session-Id", "session")
            .Respond("application/json", """{"result":"success","arguments":{"version":"4.0.5"}}""");

        // Act
        var version = await _client.GetVersionAsync(Settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(version, Is.EqualTo("4.0.5"));
    }

    [Test]
    public async Task AddTorrentAsync_ReturnsExistingHash_WhenMagnetIsDuplicate()
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("torrent-add")
            .WithPartialContent("\"filename\":\"magnet:?xt=urn:btih:")
            .WithPartialContent("\"paused\":true")
            .WithPartialContent("\"download-dir\":\"/media\"")
            .Respond("application/json", """
                {"result":"success","arguments":{
                    "torrent-duplicate":{"hashString":"abcdef0123456789abcdef0123456789abcdef01"}}}
                """);

        // Act
        var hash = await _client.AddTorrentAsync(Settings, MagnetPayload, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(hash, Is.EqualTo(Hash));
    }

    [Test]
    public void AddTorrentAsync_Throws_WhenConfirmationIsMissing()
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint)
            .Respond("application/json", """{"result":"success","arguments":{}}""");

        // Act & Assert
        Assert.ThrowsAsync<InvalidOperationException>(
            () => _client.AddTorrentAsync(Settings, MagnetPayload, CancellationToken.None));
    }

    [TestCase("invalid or corrupt torrent file", false)]
    [TestCase("unrecognized info", false)]
    [TestCase("download directory path is not absolute", true)]
    public void AddTorrentAsync_ReportsTheReason_WhenDaemonRefuses(string reason, bool transient)
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint)
            .Respond("application/json", $$$"""{"result":"{{{reason}}}","arguments":{}}""");

        // Act
        var error = Assert.ThrowsAsync<ReleasePayloadRejectedException>(
            () => _client.AddTorrentAsync(Settings, MagnetPayload, CancellationToken.None));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Message, Does.Contain(reason));
            Assert.That(error.Transient, Is.EqualTo(transient));
        }
    }

    [Test]
    public async Task GetDownloadsAsync_HoldsCompletedDownload_WhenDaemonStillSeeds()
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("torrent-get")
            .WithPartialContent("\"ids\":[\"abcdef0123456789abcdef0123456789abcdef01\"]")
            .Respond("application/json", Torrent);

        // Act
        var results = await _client.GetDownloadsAsync(Settings, [Hash], CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results[Hash].Status, Is.EqualTo(DownloadStatus.Downloaded));
            Assert.That(results[Hash].ProgressPercent, Is.EqualTo(100m));
            Assert.That(results[Hash].HeldByPolicy, Is.True);
            Assert.That(results[Hash].OutputPath, Is.EqualTo("/downloads/Movie_ Part Two"));
        }
    }

    [TestCase(1073741824, 16384, DownloadStatus.Paused)]
    [TestCase(0, 0, DownloadStatus.Paused)]
    [TestCase(1073741824, 0, DownloadStatus.Downloaded)]
    public async Task GetDownloadsAsync_ChecksRemainingBytes_WhenStoppedProgressRoundsToOne(
        long sizeWhenDone,
        long leftUntilDone,
        DownloadStatus expected)
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("torrent-get")
            .WithPartialContent("sizeWhenDone")
            .WithPartialContent("leftUntilDone")
            .Respond("application/json", $$$"""
                {"result":"success","arguments":{"torrents":[
                    {"hashString":"abcdef0123456789abcdef0123456789abcdef01","status":0,
                     "files":[{"name":"Movie_ Part Two/a.mkv"},{"name":"Movie_ Part Two/b.srt"}],
                     "downloadDir":"/downloads","percentDone":1.0000,
                     "sizeWhenDone":{{{sizeWhenDone}}},"leftUntilDone":{{{leftUntilDone}}},
                     "error":0,"errorString":""}
                ]}}
                """);

        // Act
        var results = await _client.GetDownloadsAsync(Settings, [Hash], CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(results[Hash].Status, Is.EqualTo(expected));
    }

    [TestCase(1)]
    [TestCase(2)]
    public async Task GetDownloadsAsync_KeepsHold_WhenTorrentIsRechecked(int status)
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("torrent-get")
            .Respond("application/json", $$$"""
                {"result":"success","arguments":{"torrents":[
                    {"hashString":"abcdef0123456789abcdef0123456789abcdef01","status":{{{status}}},
                     "files":[{"name":"Movie_ Part Two/a.mkv"},{"name":"Movie_ Part Two/b.srt"}],
                     "downloadDir":"/downloads","percentDone":1,"sizeWhenDone":1073741824,
                     "leftUntilDone":0,"error":0,"errorString":""}
                ]}}
                """);

        // Act
        var results = await _client.GetDownloadsAsync(Settings, [Hash], CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results[Hash].Status, Is.EqualTo(DownloadStatus.Downloading));
            Assert.That(results[Hash].HeldByPolicy, Is.True);
        }
    }

    [TestCase(true, "\"delete-local-data\":true")]
    [TestCase(false, "\"delete-local-data\":false")]
    public async Task RemoveTorrentAsync_UsesStableHashAndDeletionFlag_WhenPresent(bool deleteFiles, string expected)
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("torrent-get")
            .Respond("application/json", Torrent);
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("torrent-remove")
            .WithPartialContent("\"ids\":[\"abcdef0123456789abcdef0123456789abcdef01\"]")
            .WithPartialContent(expected)
            .Respond("application/json", """{"result":"success","arguments":{}}""");

        // Act
        var result = await _client.RemoveTorrentAsync(Settings, Hash, deleteFiles, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.True);
    }

    [Test]
    public async Task SetPausedAsync_ConfirmsPause_WhenFirstReadStillShowsSeeding()
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("torrent-stop")
            .Respond("application/json", """{"result":"success","arguments":{}}""");
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("torrent-get")
            .Respond("application/json", Torrent);
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("torrent-get")
            .Respond("application/json", """
                {"result":"success","arguments":{"torrents":[
                    {"hashString":"abcdef0123456789abcdef0123456789abcdef01","status":0,"error":0}
                ]}}
                """);

        // Act
        var result = await _client.SetPausedAsync(Settings, Hash, true, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.True);
    }

    [TestCase(true, 0, 3, false)]
    [TestCase(false, 4, 3, false)]
    [TestCase(true, 0, 1, true)]
    [TestCase(false, 4, 2, true)]
    public async Task SetPausedAsync_ConfirmsOnlyUsableState_WhenDaemonReportsError(
        bool paused,
        int status,
        int error,
        bool expected)
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint)
            .Respond("application/json", """{"result":"success","arguments":{}}""");
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("torrent-get")
            .WithPartialContent("\"error\"")
            .Respond("application/json", $$$"""
                {"result":"success","arguments":{"torrents":[
                    {"hashString":"abcdef0123456789abcdef0123456789abcdef01","status":{{{status}}},"error":{{{error}}}}
                ]}}
                """);

        // Act
        var result = await _client.SetPausedAsync(Settings, Hash, paused, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }

    [TestCase(false, "torrent-start", true)]
    [TestCase(true, "torrent-stop", false)]
    public async Task SetPausedAsync_ChecksActualState_WhenStillSeeding(bool paused, string method, bool expected)
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent(method)
            .Respond("application/json", """{"result":"success","arguments":{}}""");
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("torrent-get")
            .Respond("application/json", Torrent);

        // Act
        var result = await _client.SetPausedAsync(Settings, Hash, paused, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }
}
