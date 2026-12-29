using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Newznab;
using Magpie.Models;
using Magpie.Models.Enums;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Newznab;

[TestFixture]
public class NewznabIndexerIntegrationTests
{
    private const string ValidCapsXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<caps>
  <server version=""1.0"" title=""NZBGeek"" />
  <searching>
    <search available=""yes"" supportedParams=""q""/>
    <movie-search available=""yes"" supportedParams=""imdbid,q""/>
    <tv-search available=""yes"" supportedParams=""q,season,ep""/>
  </searching>
</caps>";

    private const string ValidRssXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<rss version=""2.0"" xmlns:newznab=""http://www.newznab.com/DTD/2010/feeds/attributes/"">
  <channel>
    <item>
      <title>Test.Release</title>
      <guid isPermaLink=""false"">guid-123</guid>
      <link>https://api.nzbgeek.info/get/123.nzb?apikey=secret</link>
      <enclosure url=""https://api.nzbgeek.info/get/123.nzb?apikey=secret"" length=""1000"" type=""application/x-nzb"" />
      <newznab:attr name=""size"" value=""1000"" />
    </item>
  </channel>
</rss>";

    private const string Error100Xml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<error code=""100"" description=""Incorrect user credentials"" />";

    private const string Error300Xml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<error code=""300"" description=""No such item"" />";

    private const string Error500Xml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<error code=""500"" description=""Request limit reached"" />";

    private readonly NewznabPreset _preset = new("nzbgeek", "NZBGeek", "https://api.nzbgeek.info");

    private readonly IReadOnlyDictionary<string, string> _settings = new Dictionary<string, string>
    {
        ["apiKey"] = "geek-secret-key",
    };

    private Mock<INewznabClient> _client = null!;
    private NewznabIndexerIntegration _integration = null!;

    [SetUp]
    public void SetUp()
    {
        _client = new Mock<INewznabClient>(MockBehavior.Strict);
        _client.Setup(c => c.GetStringAsync(
            It.Is<Uri>(u => u.Query.Contains("t=caps")),
            It.IsAny<NewznabSettings>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(ValidCapsXml);
        _integration = new NewznabIndexerIntegration(
            _preset,
            _client.Object,
            NullLogger<NewznabIndexerIntegration>.Instance);
    }

    [Test]
    public void ProviderType_MatchesPreset_WhenCreated()
    {
        // Arrange

        // Act
        var providerType = _integration.ProviderType;

        // Assert
        Assert.That(providerType, Is.EqualTo("nzbgeek"));
    }

    [Test]
    public void DisplayName_MatchesPreset_WhenCreated()
    {
        // Arrange

        // Act
        var displayName = _integration.DisplayName;

        // Assert
        Assert.That(displayName, Is.EqualTo("NZBGeek"));
    }

    [Test]
    public async Task ValidateSettingsAsync_ReturnsValid_WhenSettingsComplete()
    {
        // Arrange

        // Act
        var result = await _integration.ValidateSettingsAsync(_settings).ConfigureAwait(false);

        // Assert
        Assert.That(result.IsValid, Is.True);
    }

    [Test]
    public async Task ValidateSettingsAsync_ReturnsInvalid_WhenApiKeyMissing()
    {
        // Arrange
        var emptySettings = new Dictionary<string, string>();

        // Act
        var result = await _integration.ValidateSettingsAsync(emptySettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Issues, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsSuccess_WhenCapsSucceeds()
    {
        // Arrange
        _client.Setup(c => c.GetStringAsync(
            It.Is<Uri>(u => u.Query.Contains("t=caps") && u.Query.Contains("apikey=geek-secret-key")),
            It.IsAny<NewznabSettings>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(ValidCapsXml);
        _client.Setup(c => c.GetStringAsync(
            It.Is<Uri>(u => u.Query.Contains("t=search")),
            It.IsAny<NewznabSettings>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(ValidRssXml);

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True);
            Assert.That(result.Message, Does.Contain("Connected to NZBGeek"));
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.None));
        }
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsAuthFailure_WhenAuthErrorXmlReturned()
    {
        // Arrange
        _client.Setup(c => c.GetStringAsync(
                It.IsAny<Uri>(),
                It.IsAny<NewznabSettings>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Error100Xml);

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Auth));
            Assert.That(result.Message, Is.EqualTo("Incorrect user credentials"));
        }
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsTransientFailure_WhenRequestLimitErrorXmlReturned()
    {
        // Arrange
        _client.Setup(c => c.GetStringAsync(
                It.IsAny<Uri>(),
                It.IsAny<NewznabSettings>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Error500Xml);

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Transient));
            Assert.That(result.Message, Does.Contain("temporarily unavailable"));
        }
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsTransient_WhenHttpFails()
    {
        // Arrange
        _client.Setup(c => c.GetStringAsync(
                It.IsAny<Uri>(),
                It.IsAny<NewznabSettings>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Connection refused"));

        // Act
        var result = await _integration.TestConnectionAsync(_settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Transient));
        }
    }

    [Test]
    public async Task SearchAsync_QueriesTvSearch_WhenTvCriteriaProvided()
    {
        // Arrange
        Uri? requestedUri = null;
        _client.Setup(c => c.GetStringAsync(
            It.Is<Uri>(u => !u.Query.Contains("t=caps")),
            It.IsAny<NewznabSettings>(),
            It.IsAny<CancellationToken>()))
            .Callback<Uri, NewznabSettings, CancellationToken>((u, _, _) => requestedUri = u)
            .ReturnsAsync(ValidRssXml);

        var request = new ReleaseSearchRequest
        {
            Title = "Show",
            Criteria = new Dictionary<string, IReadOnlyList<string>>
            {
                ["season"] = ["2"],
                ["ep"] = ["5"],
            },
        };

        // Act
        var releases = await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(requestedUri, Is.Not.Null);
            Assert.That(requestedUri!.Query, Does.Contain("t=tvsearch"));
            Assert.That(requestedUri.Query, Does.Contain("season=2"));
            Assert.That(requestedUri.Query, Does.Contain("ep=5"));
            Assert.That(requestedUri.Query, Does.Contain("extended=1"));
            Assert.That(requestedUri.Query, Does.Contain("apikey=geek-secret-key"));
            Assert.That(releases, Is.Not.Empty);
        }
    }

    [Test]
    public async Task SearchAsync_QueriesMovie_WhenImdbIdProvided()
    {
        // Arrange
        Uri? requestedUri = null;
        _client.Setup(c => c.GetStringAsync(
            It.Is<Uri>(u => !u.Query.Contains("t=caps")),
            It.IsAny<NewznabSettings>(),
            It.IsAny<CancellationToken>()))
            .Callback<Uri, NewznabSettings, CancellationToken>((u, _, _) => requestedUri = u)
            .ReturnsAsync(ValidRssXml);

        var request = new ReleaseSearchRequest
        {
            IdSearchParameter = "imdbid",
            IdSearchValue = "tt1234567",
        };

        // Act
        var releases = await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(requestedUri, Is.Not.Null);
            Assert.That(requestedUri!.Query, Does.Contain("t=movie"));
            Assert.That(requestedUri.Query, Does.Contain("imdbid=1234567"));
            Assert.That(releases, Is.Not.Empty);
        }
    }

    [Test]
    public async Task SearchAsync_QueriesSearch_WhenGenericKeywordProvided()
    {
        // Arrange
        Uri? requestedUri = null;
        _client.Setup(c => c.GetStringAsync(
            It.Is<Uri>(u => !u.Query.Contains("t=caps")),
            It.IsAny<NewznabSettings>(),
            It.IsAny<CancellationToken>()))
            .Callback<Uri, NewznabSettings, CancellationToken>((u, _, _) => requestedUri = u)
            .ReturnsAsync(ValidRssXml);

        var request = new ReleaseSearchRequest
        {
            Title = "Ubuntu",
        };

        // Act
        var releases = await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(requestedUri, Is.Not.Null);
            Assert.That(requestedUri!.Query, Does.Contain("t=search"));
            Assert.That(requestedUri.Query, Does.Contain("q=Ubuntu"));
            Assert.That(releases, Is.Not.Empty);
        }
    }

    [Test]
    public async Task SearchAsync_ReturnsEmpty_WhenIndexerReturnsError300()
    {
        // Arrange
        _client.Setup(c => c.GetStringAsync(
            It.Is<Uri>(u => !u.Query.Contains("t=caps")),
            It.IsAny<NewznabSettings>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(Error300Xml);

        var request = new ReleaseSearchRequest
        {
            Title = "Nonexistent",
        };

        // Act
        var releases = await _integration.SearchAsync(request, _settings, default).ConfigureAwait(false);

        // Assert
        Assert.That(releases, Is.Empty);
    }

    [Test]
    public void SearchAsync_ThrowsAuthenticationException_WhenAuthError100Returned()
    {
        // Arrange
        _client.Setup(c => c.GetStringAsync(
            It.Is<Uri>(u => !u.Query.Contains("t=caps")),
            It.IsAny<NewznabSettings>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(Error100Xml);

        var request = new ReleaseSearchRequest
        {
            Title = "Movie",
        };

        // Act & Assert
        Assert.ThrowsAsync<NewznabAuthenticationException>(
            () => _integration.SearchAsync(request, _settings, default));
    }

    [Test]
    public async Task FetchPayloadAsync_ReattachesApiKey_WhenHostMatches()
    {
        // Arrange
        Uri? fetchedUri = null;
        using var response = new HttpResponseMessage();
        _client.Setup(c => c.GetAsync(
                It.IsAny<Uri>(),
                It.IsAny<NewznabSettings>(),
                It.IsAny<CancellationToken>()))
            .Callback<Uri, NewznabSettings, CancellationToken>((u, _, _) => fetchedUri = u)
            .ReturnsAsync(response);

        var payloadUrl = new Uri("https://api.nzbgeek.info/api?t=get&id=123");

        // Act
        var result = await _integration.FetchPayloadAsync(payloadUrl, _settings, default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fetchedUri, Is.Not.Null);
            Assert.That(fetchedUri!.Query, Does.Contain("apikey=geek-secret-key"));
            Assert.That(result, Is.SameAs(response));
        }
    }

    [Test]
    public async Task FetchPayloadAsync_ReturnsNull_WhenHostDoesNotMatch()
    {
        // Arrange
        var untrustedUrl = new Uri("https://untrusted.example.com/api?t=get&id=123");

        // Act
        var result = await _integration.FetchPayloadAsync(untrustedUrl, _settings, default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.Null);
    }
}
