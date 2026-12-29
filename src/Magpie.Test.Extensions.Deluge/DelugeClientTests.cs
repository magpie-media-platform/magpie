using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Deluge;
using Magpie.Models.Enums;
using Magpie.Torrents;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using MonoTorrent;

using Moq;

using NUnit.Framework;

using RichardSzalay.MockHttp;

namespace Magpie.Test.Extensions.Deluge;

[TestFixture]
public class DelugeClientTests
{
    private const string Endpoint = "http://localhost:8112/json";
    private const string Hash = "abcdef0123456789abcdef0123456789abcdef01";
    private const string Magnet = $"magnet:?xt=urn:btih:{Hash}";
    private const string Login = """{"result":true,"error":null,"id":1}""";
    private const string Connected = """{"result":true,"error":null,"id":2}""";
    private const string Hosts = """{"result":[["host","localhost",58846]],"error":null,"id":3}""";

    private const string Paused = """
        {"result":{"abcdef0123456789abcdef0123456789abcdef01":{"state":"Paused"}},"error":null,"id":4}
        """;

    private static readonly TorrentPayload MagnetPayload = new(Magnet, true, MagnetLink.Parse(Magnet).InfoHashes);

    private static readonly DelugeSettings Settings = DelugeSettings.Parse(
        new Dictionary<string, string>
        {
            ["host"] = Endpoint,
            ["password"] = "secret",
            ["label"] = "Movies",
            ["paused"] = "true",
            ["downloadDirectory"] = "/media"
        });

    private MockHttpMessageHandler _handler = null!;
    private HttpClient _httpClient = null!;
    private DelugeClient _client = null!;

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
        _client = new DelugeClient(_httpClient, timeProvider.Object, NullLogger<DelugeClient>.Instance);
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("\"method\":\"auth.login\",\"params\":[\"secret\"]")
            .Respond("application/json", Login);
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("web.connected")
            .Respond("application/json", Connected);
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("web.get_hosts")
            .Respond("application/json", Hosts);
    }

    [TearDown]
    public void TearDown()
    {
        _httpClient.Dispose();
        _handler.Dispose();
    }

    [Test]
    public async Task GetVersionAsync_IsolatesLoginCookie_WhenCredentialsChange()
    {
        // Arrange
        var login = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Login)
        };
        login.Headers.Add("Set-Cookie", "_session_id=first; Path=/deluge/json");
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("auth.login").Respond(_ => login);
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithHeaders("Cookie", "_session_id=first")
            .WithPartialContent("web.connected")
            .Respond("application/json", Connected);
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithHeaders("Cookie", "_session_id=first")
            .WithPartialContent("web.get_hosts")
            .Respond("application/json", Hosts);
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithHeaders("Cookie", "_session_id=first")
            .WithPartialContent("daemon.get_version")
            .Respond("application/json", """{"result":"2.1.1","error":null,"id":4}""");
        _handler.Expect(HttpMethod.Post, Endpoint)
            .With(request => !request.Headers.Contains("Cookie"))
            .WithPartialContent("\"params\":[\"wrong\"]")
            .Respond("application/json", """{"result":false,"error":null,"id":1}""");
        var invalid = DelugeSettings.Parse(new Dictionary<string, string>
        {
            ["host"] = Endpoint,
            ["password"] = "wrong"
        });

        // Act
        var version = await _client.GetVersionAsync(Settings, CancellationToken.None).ConfigureAwait(false);
        var error = Assert.ThrowsAsync<HttpRequestException>(
            () => _client.GetVersionAsync(invalid, CancellationToken.None));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(version, Is.EqualTo("2.1.1"));
            Assert.That(error!.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        }
    }

    [Test]
    public async Task GetVersionAsync_ConfirmsDaemonConnection_WhenInitiallyDisconnected()
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("auth.login").Respond("application/json", Login);
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("web.connected")
            .Respond("application/json", """{"result":false,"error":null,"id":2}""");
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("web.get_hosts")
            .Respond("application/json", Hosts);
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("\"method\":\"web.connect\",\"params\":[\"host\"]")
            .Respond("application/json", """{"result":[],"error":null,"id":4}""");
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("web.connected")
            .Respond("application/json", """{"result":true,"error":null,"id":5}""");
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("daemon.get_version")
            .Respond("application/json", """{"result":"2.1.1","error":null,"id":6}""");

        // Act
        var version = await _client.GetVersionAsync(Settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(version, Is.EqualTo("2.1.1"));
    }

    [Test]
    public async Task AddTorrentAsync_ReusesExistingTransfer_WhenPreviousSubmissionSucceeded()
    {
        // Arrange
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .Respond("application/json", Paused);

        // Act
        var hash = await _client.AddTorrentAsync(Settings, MagnetPayload, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(hash, Is.EqualTo(Hash));
    }

    [Test]
    public async Task AddTorrentAsync_AppliesLowercaseLabel_WhenMagnetAccepted()
    {
        // Arrange
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .Respond("application/json", """{"result":{},"error":null,"id":4}""");
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.add_torrent_magnet")
            .WithPartialContent("\"add_paused\":true")
            .WithPartialContent("\"download_location\":\"/media\"")
            .Respond("application/json", """
                {"result":"abcdef0123456789abcdef0123456789abcdef01","error":null,"id":5}
                """);
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("label.get_labels")
            .Respond("application/json", """{"result":["movies"],"error":null,"id":6}""");
        var apply = _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("label.set_torrent")
            .WithPartialContent("\"params\":[\"abcdef0123456789abcdef0123456789abcdef01\",\"movies\"]")
            .Respond("application/json", """{"result":null,"error":null,"id":7}""");

        // Act
        var hash = await _client.AddTorrentAsync(Settings, MagnetPayload, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hash, Is.EqualTo(Hash));
            Assert.That(_handler.GetMatchCount(apply), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task AddTorrentAsync_ReturnsAcceptedHash_WhenLabelRequestTimesOut()
    {
        // Arrange
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .Respond("application/json", """{"result":{},"error":null,"id":4}""");
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.add_torrent_magnet")
            .Respond("application/json", """
                {"result":"abcdef0123456789abcdef0123456789abcdef01","error":null,"id":5}
                """);
        var labels = _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("label.get_labels")
            .Throw(new TaskCanceledException("The request timed out.", new TimeoutException()));

        // Act
        var hash = await _client.AddTorrentAsync(Settings, MagnetPayload, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hash, Is.EqualTo(Hash));
            Assert.That(_handler.GetMatchCount(labels), Is.EqualTo(1));
        }
    }

    [Test]
    public void AddTorrentAsync_Throws_WhenDaemonReturnsNull()
    {
        // Arrange
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .Respond("application/json", """{"result":{},"error":null,"id":4}""");
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.add_torrent_magnet")
            .Respond("application/json", """{"result":null,"error":null,"id":5}""");

        // Act & Assert
        Assert.ThrowsAsync<InvalidOperationException>(
            () => _client.AddTorrentAsync(Settings, MagnetPayload, CancellationToken.None));
    }

    [Test]
    public async Task GetDownloadsAsync_UsesActualRoot_WhenDisplayNameDiffers()
    {
        // Arrange
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .WithPartialContent("\"id\":[\"abcdef0123456789abcdef0123456789abcdef01\"]")
            .Respond("application/json", """
                {"result":{"abcdef0123456789abcdef0123456789abcdef01":{
                    "name":"Display name","download_location":"/media","files":[{"path":"Movie/Main.mkv"}],
                    "state":"Queued","progress":100,"message":"","ratio":1,"stop_ratio":2,"stop_at_ratio":true
                }},"error":null,"id":4}
                """);

        // Act
        var results = await _client.GetDownloadsAsync(Settings, [Hash], CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results[Hash].OutputPath, Is.EqualTo("/media/Movie"));
            Assert.That(results[Hash].Status, Is.EqualTo(DownloadStatus.Downloaded));
            Assert.That(results[Hash].HeldByPolicy, Is.True);
        }
    }

    [TestCase("true", true)]
    [TestCase("false", false)]
    public async Task GetDownloadsAsync_KeepsHold_WhenOnlyTheSessionIsPaused(string sessionPaused, bool held)
    {
        // Arrange
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .Respond("application/json", """
                {"result":{"abcdef0123456789abcdef0123456789abcdef01":{
                    "download_location":"/media","files":[{"path":"Movie/Main.mkv"}],
                    "state":"Paused","progress":100,"message":"","ratio":1,"stop_ratio":2,"stop_at_ratio":true
                }},"error":null,"id":4}
                """);
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.is_session_paused")
            .Respond("application/json", $$"""{"result":{{sessionPaused}},"error":null,"id":5}""");

        // Act
        var results = await _client.GetDownloadsAsync(Settings, [Hash], CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results[Hash].Status, Is.EqualTo(DownloadStatus.Downloaded));
            Assert.That(results[Hash].HeldByPolicy, Is.EqualTo(held));
        }
    }

    [Test]
    public async Task GetVersionAsync_SendsPlainJsonContentType_WhenCalled()
    {
        // Arrange
        _handler.When(HttpMethod.Post, Endpoint)
            .With(request => request.Content!.Headers.ContentType!.ToString() == "application/json")
            .WithPartialContent("daemon.get_version")
            .Respond("application/json", """{"result":"2.0.3","error":null,"id":4}""");

        // Act
        var version = await _client.GetVersionAsync(Settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(version, Is.EqualTo("2.0.3"));
    }

    [TestCase("Checking", 30, 30)]
    [TestCase("Moving", 30, 30)]
    [TestCase("Moving", 125, 100)]
    [TestCase("Moving", -1, 0)]
    public async Task GetDownloadsAsync_KeepsHoldAndBoundsProgress_WhenClientWorksOnFiles(
        string state,
        int progress,
        int expected)
    {
        // Arrange
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .Respond("application/json", $$$"""
                {"result":{"abcdef0123456789abcdef0123456789abcdef01":{
                    "download_location":"/media","files":[{"path":"Movie/Main.mkv"}],
                    "state":"{{{state}}}","progress":{{{progress}}},"message":"","ratio":1,
                    "stop_ratio":2,"stop_at_ratio":true
                }},"error":null,"id":4}
                """);

        // Act
        var results = await _client.GetDownloadsAsync(Settings, [Hash], CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results[Hash].Status, Is.EqualTo(DownloadStatus.Downloading));
            Assert.That(results[Hash].HeldByPolicy, Is.True);
            Assert.That(results[Hash].ProgressPercent, Is.EqualTo(expected));
        }
    }

    [Test]
    public void RemoveTorrentAsync_RejectsRemoval_WhenConnectedWebUiListsMultipleDaemons()
    {
        // Arrange
        _handler.Expect(HttpMethod.Post, Endpoint).WithPartialContent("auth.login").Respond("application/json", Login);
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("web.connected")
            .Respond("application/json", Connected);
        _handler.Expect(HttpMethod.Post, Endpoint)
            .WithPartialContent("web.get_hosts")
            .Respond("application/json", """{"result":[["first"],["second"]],"error":null,"id":3}""");
        var lookup = _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .Respond("application/json", Paused);
        var remove = _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.remove_torrent")
            .Respond("application/json", """{"result":true,"error":null,"id":5}""");

        // Act & Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.ThrowsAsync<ValidationException>(
                () => _client.RemoveTorrentAsync(Settings, Hash, true, CancellationToken.None));
            Assert.That(_handler.GetMatchCount(lookup), Is.Zero);
            Assert.That(_handler.GetMatchCount(remove), Is.Zero);
            _handler.VerifyNoOutstandingExpectation();
        }
    }

    [TestCase(true, "\"abcdef0123456789abcdef0123456789abcdef01\",true")]
    [TestCase(false, "\"abcdef0123456789abcdef0123456789abcdef01\",false")]
    public async Task RemoveTorrentAsync_HonorsDeletionFlag_WhenPresent(bool deleteFiles, string expected)
    {
        // Arrange
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .Respond("application/json", Paused);
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.remove_torrent")
            .WithPartialContent(expected)
            .Respond("application/json", """{"result":true,"error":null,"id":5}""");

        // Act
        var removed = await _client.RemoveTorrentAsync(Settings, Hash, deleteFiles, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(removed, Is.True);
    }

    [Test]
    public void RemoveTorrentAsync_PropagatesFailure_WhenResponseLost()
    {
        // Arrange
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .Respond("application/json", Paused);
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.remove_torrent")
            .Respond(HttpStatusCode.BadGateway);

        // Act & Assert
        Assert.ThrowsAsync<HttpRequestException>(
            () => _client.RemoveTorrentAsync(Settings, Hash, false, CancellationToken.None));
    }

    [Test]
    public async Task SetPausedAsync_ConfirmsResume_WhenFirstReadStillShowsPaused()
    {
        // Arrange
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.resume_torrent")
            .Respond("application/json", """{"result":null,"error":null,"id":4}""");
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .WithPartialContent("\"id\":5")
            .Respond("application/json", """
                {"result":{"abcdef0123456789abcdef0123456789abcdef01":{"state":"Paused"}},"error":null,"id":5}
                """);
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .WithPartialContent("\"id\":6")
            .Respond("application/json", """
                {"result":{"abcdef0123456789abcdef0123456789abcdef01":{"state":"Downloading"}},"error":null,"id":6}
                """);

        // Act
        var result = await _client.SetPausedAsync(Settings, Hash, false, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.True);
    }

    [TestCase(true, "core.pause_torrent", true)]
    [TestCase(false, "core.resume_torrent", false)]
    public async Task SetPausedAsync_ChecksActualState_WhenStillPaused(bool paused, string method, bool expected)
    {
        // Arrange
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent(method)
            .Respond("application/json", """{"result":null,"error":null,"id":4}""");
        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .WithPartialContent("\"id\":5")
            .Respond("application/json", """
                {"result":{"abcdef0123456789abcdef0123456789abcdef01":{"state":"Paused"}},"error":null,"id":5}
                """);

        _handler.When(HttpMethod.Post, Endpoint)
            .WithPartialContent("core.get_torrents_status")
            .WithPartialContent("\"id\":6")
            .Respond("application/json", """
                {"result":{"abcdef0123456789abcdef0123456789abcdef01":{"state":"Paused"}},"error":null,"id":6}
                """);

        // Act
        var result = await _client.SetPausedAsync(Settings, Hash, paused, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }
}
