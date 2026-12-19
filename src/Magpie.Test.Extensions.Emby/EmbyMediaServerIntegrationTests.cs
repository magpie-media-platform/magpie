using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using Magpie.Extensions.Emby;
using Magpie.Models;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Sdk.Caching;
using Magpie.Sdk.Integrations;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

using RichardSzalay.MockHttp;

namespace Magpie.Test.Extensions.Emby;

[TestFixture]
public class EmbyMediaServerIntegrationTests
{
    private static readonly IReadOnlyDictionary<string, string> ValidSettings =
        new Dictionary<string, string>
        {
            ["host"] = "http://emby.local:8096",
            ["apiKey"] = "test-api-key"
        };

    private const string SystemInfoJson =
        "{\"ServerName\":\"test-server\",\"Version\":\"4.8.8.0\"," +
        "\"Id\":\"emby-server-id-123\",\"OperatingSystem\":\"Linux\"}";

    private const string VirtualFoldersJson =
        "{\"Items\":[{\"Name\":\"Movies\",\"ItemId\":\"lib-movies-1\",\"Locations\":[\"/data/movies\"]," +
        "\"CollectionType\":\"movies\"}," +
        "{\"Name\":\"TV Shows\",\"ItemId\":\"lib-tv-2\",\"Locations\":[\"/data/tv\"]," +
        "\"CollectionType\":\"tvshows\"}]}";

    private const string ItemsSearchJson =
        "{\"Items\":[{\"Id\":\"item-456\",\"Name\":\"Inception\",\"Type\":\"Movie\"," +
        "\"ProviderIds\":{\"Imdb\":\"tt1375666\",\"Tmdb\":\"27205\"}}],\"TotalRecordCount\":1}";

    private const string EmptySearchJson =
        "{\"Items\":[],\"TotalRecordCount\":0}";

    private const string Mismatch = """{"Type":"Episode","Id":"44","ProviderIds":{"Tmdb":"42","Imdb":"tt999"}}""";

    private const string Episode = """{"Type":"Episode","Id":"11","Name":"Shared title","ProviderIds":{"Tmdb":"42"}}""";

    private const string EpisodeCopy =
        """{"Type":"Episode","Id":"12","Name":"Shared title","ProviderIds":{"Tmdb":"42"}}""";

    private const string Series =
        """{"Type":"Series","Id":"22","Name":"Shared title","ProviderIds":{"Tmdb":"42","Imdb":"tt123"}}""";

    private const string Season = """{"Type":"Season","Id":"33","ProviderIds":{"Tmdb":"42"}}""";

    private List<string> _resolutionKeys = null!;
    private MockHttpMessageHandler _handler = null!;
    private EmbyClient _client = null!;
    private EmbyMediaServerIntegration _integration = null!;

    [SetUp]
    public void SetUp()
    {
        _resolutionKeys = [];
        var cache = new Mock<ICache>();
        cache.Setup(instance => instance.Set(It.IsAny<string>(), It.IsAny<string?>()))
            .Callback<string, string?>((key, _) => _resolutionKeys.Add(key));
        var cacheFactory = new Mock<ICacheFactory>();
        cacheFactory.Setup(factory => factory.GetOrCreate(It.IsAny<string>(), It.IsAny<Func<CachePolicy>>()))
            .Returns(cache.Object);
        _handler = new MockHttpMessageHandler();
        _client = new EmbyClient(new HttpClient(_handler, false), NullLogger<EmbyClient>.Instance);
        _integration = new EmbyMediaServerIntegration(
            cacheFactory.Object,
            NullLogger<EmbyMediaServerIntegration>.Instance,
            _client);
    }

    [TearDown]
    public void TearDown()
    {
        _handler.Dispose();
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsServerIdentity_WhenSettingsAreValid()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://emby.local:8096/System/Info")
            .WithHeaders("X-Emby-Token", "test-api-key")
            .Respond("application/json", SystemInfoJson);

        // Act
        var result = await _integration.TestConnectionAsync(ValidSettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.None));
            Assert.That(result.Message, Is.EqualTo("Connected to Emby test-server 4.8.8.0"));
        }
    }

    [TestCase("")]
    [TestCase("null")]
    [TestCase("{}")]
    public async Task TestConnectionAsync_ReportsFailure_WhenSystemInfoHasNoIdentity(string body)
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://emby.local:8096/System/Info")
            .Respond("application/json", body);

        // Act
        var result = await _integration.TestConnectionAsync(ValidSettings).ConfigureAwait(false);

        // Assert
        Assert.That(result.Success, Is.False);
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsAuthenticationFailure_WhenUnauthorized()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://emby.local:8096/System/Info")
            .Respond(HttpStatusCode.Unauthorized);

        // Act
        var result = await _integration.TestConnectionAsync(ValidSettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Auth));
            Assert.That(result.Message, Is.EqualTo("Authentication required or invalid API key"));
        }
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsAuthenticationFailure_WhenForbidden()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://emby.local:8096/System/Info")
            .Respond(HttpStatusCode.Forbidden);

        // Act
        var result = await _integration.TestConnectionAsync(ValidSettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Auth));
        }
    }

    [TestCase(HttpStatusCode.RequestTimeout)]
    [TestCase(HttpStatusCode.TooManyRequests)]
    public async Task TestConnectionAsync_ReturnsTransientFailure_WhenServerAsksForRetry(HttpStatusCode status)
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://emby.local:8096/System/Info").Respond(status);

        // Act
        var result = await _integration.TestConnectionAsync(ValidSettings).ConfigureAwait(false);

        // Assert
        Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Transient));
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsNetworkFailure_WhenRequestThrows()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://emby.local:8096/System/Info")
            .Throw(new HttpRequestException("Connection refused"));

        // Act
        var result = await _integration.TestConnectionAsync(ValidSettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Transient));
            Assert.That(result.Message, Is.EqualTo("Connection refused"));
        }
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsFailure_WhenHostIsMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string> { ["apiKey"] = "test-api-key" };

        // Act
        var result = await _integration.TestConnectionAsync(settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Fatal));
        }
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsFailure_WhenApiKeyIsMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string> { ["host"] = "http://emby.local:8096" };

        // Act
        var result = await _integration.TestConnectionAsync(settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Fatal));
        }
    }

    [Test]
    public async Task ValidateSettingsAsync_ReturnsValid_WhenHostIsHttpOrHttps()
    {
        // Arrange
        var settings = new Dictionary<string, string> { ["host"] = "https://emby.local:8920" };

        // Act
        var result = await _integration.ValidateSettingsAsync(settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.True);
            Assert.That(result.Issues, Is.Empty);
        }
    }

    [Test]
    public async Task ValidateSettingsAsync_ReturnsInvalid_WhenHostIsNotHttpOrHttps()
    {
        // Arrange
        var settings = new Dictionary<string, string> { ["host"] = "ftp://emby.local" };

        // Act
        var result = await _integration.ValidateSettingsAsync(settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Issues, Has.Count.EqualTo(1));
            Assert.That(result.Issues[0].Key, Is.EqualTo("host"));
            Assert.That(
                result.Issues[0].Message,
                Is.EqualTo("Use an absolute HTTP or HTTPS URL without credentials, a query or a fragment."));
        }
    }

    [TestCase("libraryMappings")]
    [TestCase("LibraryMappings")]
    public async Task RefreshForContentAsync_RefreshesTargetLibrary_WhenMappingMatches(string mappingsKey)
    {
        // Arrange
        var server = new MediaServer
        {
            Id = Guid.NewGuid(),
            Name = "Emby Server",
            ProviderType = Constants.ProviderTypeName,
            Enabled = true,
            Settings =
            {
                ["host"] = "http://emby.local:8096",
                ["apiKey"] = "test-api-key",
                [mappingsKey] =
                    """[{"rootFolderPath":"bad\u0000path","contentType":"movie","serverLibraryId":"skip"},""" +
                    "{\"rootFolderPath\":\"/data/movies\",\"contentType\":\"movie\",\"serverLibraryId\":\"lib-movies-1\"}]"
            }
        };

        var refreshPath =
            "http://emby.local:8096/Items/lib-movies-1/Refresh" +
            "?Recursive=true&ImageRefreshMode=Default&MetadataRefreshMode=Default";
        _handler.Expect(HttpMethod.Post, refreshPath)
            .WithHeaders("X-Emby-Token", "test-api-key")
            .Respond(HttpStatusCode.NoContent);

        // Act
        var result = await _integration.RefreshForContentAsync(
            server,
            new Dictionary<string, string> { ["tmdb"] = "27205" },
            "movie",
            "/data/movies/Inception (2010)",
            default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.True);
    }

    [Test]
    public async Task RefreshForContentAsync_RefreshesAllLibraries_WhenNoMapping()
    {
        // Arrange
        var server = new MediaServer
        {
            Id = Guid.NewGuid(),
            Name = "Emby Server",
            ProviderType = Constants.ProviderTypeName,
            Enabled = true,
            Settings =
            {
                ["host"] = "http://emby.local:8096",
                ["apiKey"] = "test-api-key"
            }
        };

        _handler.Expect(HttpMethod.Post, "http://emby.local:8096/Library/Refresh")
            .WithHeaders("X-Emby-Token", "test-api-key")
            .Respond(HttpStatusCode.NoContent);

        // Act
        var result = await _integration.RefreshForContentAsync(
            server,
            new Dictionary<string, string> { ["tmdb"] = "27205" },
            "movie",
            "/data/movies/Inception (2010)",
            default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.True);
    }

    [Test]
    public async Task RefreshForContentAsync_ReturnsFalse_WhenServerReturnsClientError()
    {
        // Arrange
        var server = new MediaServer
        {
            Id = Guid.NewGuid(),
            Name = "Emby Server",
            ProviderType = Constants.ProviderTypeName,
            Enabled = true,
            Settings =
            {
                ["host"] = "http://emby.local:8096",
                ["apiKey"] = "test-api-key"
            }
        };

        _handler.Expect(HttpMethod.Post, "http://emby.local:8096/Library/Refresh")
            .WithHeaders("X-Emby-Token", "test-api-key")
            .Respond(HttpStatusCode.NotFound);

        // Act
        var result = await _integration.RefreshForContentAsync(
            server,
            new Dictionary<string, string> { ["tmdb"] = "27205" },
            "movie",
            "/data/movies/Inception (2010)",
            default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.False);
    }

    [TestCase(HttpStatusCode.InternalServerError, "")]
    [TestCase(HttpStatusCode.OK, """{"Items":[null]}""")]
    [TestCase(HttpStatusCode.OK, "invalid json")]
    public void BuildItemDeepLinkAsync_Throws_WhenSearchRequestFails(HttpStatusCode status, string body)
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://emby.local:8096/Items*")
            .Respond(status, "application/json", body);
        var server = new MediaServer
        {
            Name = "Emby",
            ProviderType = Constants.ProviderTypeName,
            Settings = new Dictionary<string, string>(ValidSettings)
        };

        // Act
        var lookup = _integration.BuildItemDeepLinkAsync(
            server,
            new Dictionary<string, string> { ["tmdb"] = "27205" },
            "movie",
            "",
            "Inception");

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.ThrowsAsync<HttpRequestException>(async () => await lookup.ConfigureAwait(false));
            Assert.That(_resolutionKeys, Is.Empty);
        }
    }

    [Test]
    public void BuildItemDeepLinkAsync_Throws_WhenIdentityRequestFails()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://emby.local:8096/Items*")
            .Respond("application/json", ItemsSearchJson);
        _handler.Expect(HttpMethod.Get, "http://emby.local:8096/System/Info")
            .Respond(HttpStatusCode.InternalServerError);
        var server = new MediaServer
        {
            Name = "Emby",
            ProviderType = Constants.ProviderTypeName,
            Settings = new Dictionary<string, string>(ValidSettings)
        };

        // Act
        var operation = () => _integration.BuildItemDeepLinkAsync(
            server,
            new Dictionary<string, string> { ["tmdb"] = "27205" },
            "movie",
            "",
            "Inception");

        // Assert
        Assert.That(operation, Throws.InstanceOf<HttpRequestException>());
    }

    [Test]
    public async Task BuildItemDeepLinkAsync_ReturnsDirectLink_WhenItemMatchesExternalId()
    {
        // Arrange
        var server = new MediaServer
        {
            Id = Guid.NewGuid(),
            Name = "Emby Server",
            ProviderType = Constants.ProviderTypeName,
            Enabled = true,
            Settings =
            {
                ["host"] = "http://emby.local:8096",
                ["apiKey"] = "test-api-key",
                ["libraryMappings"] =
                    "[{\"rootFolderPath\":\"/data/movies\",\"contentType\":\"movie\",\"serverLibraryId\":\"lib-movies-1\"}]"
            }
        };

        var searchUrl =
            "http://emby.local:8096/Items" +
            "?recursive=true&fields=ProviderIds&IncludeItemTypes=Movie&AnyProviderIdEquals=tmdb.27205&parentId=lib-movies-1";
        _handler.When(HttpMethod.Get, searchUrl)
            .Respond("application/json", ItemsSearchJson);

        _handler.When(HttpMethod.Get, "http://emby.local:8096/System/Info")
            .Respond("application/json", SystemInfoJson);

        // Act
        var uri = await _integration.BuildItemDeepLinkAsync(
            server,
            new Dictionary<string, string> { ["tmdb"] = "27205" },
            "movie",
            "/data/movies/Inception (2010)",
            "Inception",
            default).ConfigureAwait(false);

        // Assert
        Assert.That(
            uri?.AbsoluteUri,
            Is.EqualTo("http://emby.local:8096/web/index.html#!/item?id=item-456&serverId=emby-server-id-123"));
    }

    [Test]
    public async Task BuildItemDeepLinkAsync_ReturnsNull_WhenItemNotFound()
    {
        // Arrange
        var server = new MediaServer
        {
            Id = Guid.NewGuid(),
            Name = "Emby Server",
            ProviderType = Constants.ProviderTypeName,
            Enabled = true,
            Settings =
            {
                ["host"] = "http://emby.local:8096",
                ["apiKey"] = "test-api-key"
            }
        };

        var searchUrl =
            "http://emby.local:8096/Items" +
            "?recursive=true&fields=ProviderIds&IncludeItemTypes=Movie&AnyProviderIdEquals=tmdb.999999";
        _handler.Expect(HttpMethod.Get, searchUrl)
            .Respond("application/json", EmptySearchJson);

        // Act
        var uri = await _integration.BuildItemDeepLinkAsync(
            server,
            new Dictionary<string, string> { ["tmdb"] = "999999" },
            "movie",
            "/data/movies/Unknown (2020)",
            "UnknownMovie",
            default).ConfigureAwait(false);

        // Assert
        Assert.That(uri, Is.Null);
    }

    [Test]
    public async Task BuildItemDeepLinkAsync_ReturnsNull_WhenExternalIdsAreEmpty()
    {
        // Arrange
        var server = new MediaServer
        {
            Id = Guid.NewGuid(),
            Name = "Emby Server",
            ProviderType = Constants.ProviderTypeName,
            Enabled = true,
            Settings =
            {
                ["host"] = "http://emby.local:8096",
                ["apiKey"] = "test-api-key"
            }
        };

        // Act
        var uri = await _integration.BuildItemDeepLinkAsync(
            server,
            new Dictionary<string, string>(),
            "movie",
            "/data/movies/Inception (2010)",
            "Inception",
            default).ConfigureAwait(false);

        // Assert
        Assert.That(uri, Is.Null);
    }

    [Test]
    public async Task GetVirtualFoldersAsync_ReturnsFolders_WhenRequested()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://emby.local:8096/Library/VirtualFolders/Query")
            .WithHeaders("X-Emby-Token", "test-api-key")
            .Respond("application/json", VirtualFoldersJson);

        var parsed = ValidSettings.ToEmbySettings();

        // Act
        var folders = await _client.GetVirtualFoldersAsync(parsed, default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(folders, Has.Count.EqualTo(2));
            Assert.That(folders[0].Name, Is.EqualTo("Movies"));
            Assert.That(folders[0].ItemId, Is.EqualTo("lib-movies-1"));
            Assert.That(folders[1].Name, Is.EqualTo("TV Shows"));
            Assert.That(folders[1].ItemId, Is.EqualTo("lib-tv-2"));
        }
    }

    [Test]
    public void GetVirtualFoldersAsync_ThrowsAuthenticationException_WhenApiKeyIsRejected()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://emby.local:8096/Library/VirtualFolders/Query")
            .Respond(HttpStatusCode.Unauthorized);

        var parsed = ValidSettings.ToEmbySettings();

        // Act
        var operation = () => _client.GetVirtualFoldersAsync(parsed, default);

        // Assert
        Assert.That(operation, Throws.InstanceOf<EmbyAuthenticationException>());
    }

    [Test]
    public void ToEmbySettings_Throws_WhenHostIsMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string> { ["apiKey"] = "abc" };

        // Act
        var parse = () => settings.ToEmbySettings();

        // Assert
        Assert.That(parse, Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public void ToEmbySettings_Throws_WhenApiKeyIsMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string> { ["host"] = "http://emby.local:8096" };

        // Act
        var parse = () => settings.ToEmbySettings();

        // Assert
        Assert.That(parse, Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public void ToEmbySettings_ParsesSuccessfully_WhenSettingsAreValid()
    {
        // Arrange

        // Act
        var parsed = ValidSettings.ToEmbySettings();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.Host.AbsoluteUri, Is.EqualTo("http://emby.local:8096/"));
            Assert.That(parsed.ApiKey, Is.EqualTo("test-api-key"));
        }
    }

    [TestCase("https://user:pass@server.example")]
    [TestCase("https://server.example/media?key=value")]
    [TestCase("https://server.example/media#fragment")]
    public async Task ValidateSettingsAsync_RejectsHost_WhenUrlContainsMoreThanOriginAndPath(string host)
    {
        // Arrange
        var settings = new Dictionary<string, string>(ValidSettings) { ["host"] = host };

        // Act
        var result = await _integration.ValidateSettingsAsync(settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.Throws<ArgumentException>(() => settings.ToEmbySettings());
        }
    }

    [TestCase("tv", "Original")]
    [TestCase("movie", "Corrected")]
    public async Task BuildItemDeepLinkAsync_CachesMissesSeparately_WhenSearchContextChanges(
        string contentType,
        string title)
    {
        // Arrange
        _handler.When(HttpMethod.Get, "http://emby.local:8096/Items*")
            .Respond("application/json", EmptySearchJson);
        var server = new MediaServer
        {
            Name = "Emby",
            ProviderType = Constants.ProviderTypeName,
            Settings = new Dictionary<string, string>(ValidSettings)
        };
        var ids = new Dictionary<string, string> { ["tmdb"] = "1726" };

        // Act
        await _integration.BuildItemDeepLinkAsync(server, ids, "movie", "", "Original").ConfigureAwait(false);
        await _integration.BuildItemDeepLinkAsync(server, ids, contentType, "", title).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_resolutionKeys, Has.Count.EqualTo(2));
            Assert.That(_resolutionKeys, Is.Unique);
        }
    }

    [TestCase("MusicArtist", "MusicBrainzArtist", "33")]
    [TestCase("MusicAlbum", "MusicBrainzReleaseGroup", "33")]
    [TestCase("MusicAlbum", "MusicBrainzAlbum", null)]
    [TestCase("Audio", "MusicBrainzTrack", "33")]
    [TestCase("Audio", "MusicBrainzRecording", "33")]
    [TestCase("Audio", "MusicBrainzArtist", null)]
    public async Task TryFindItemIdByExternalIdsAsync_FindsMusicByItsId_WhenTheKeyFitsTheItem(
        string type,
        string key,
        string? expected)
    {
        // Arrange
        var response = $$$"""{"Items":[{"Type":"{{{type}}}","Id":"33","ProviderIds":{"{{{key}}}":"a1"}}]}""";
        _handler.Expect(HttpMethod.Get, "http://emby.local:8096/Items*")
            .WithQueryString("IncludeItemTypes", "MusicArtist,MusicAlbum,Audio")
            .WithQueryString(
                "AnyProviderIdEquals",
                "MusicBrainzArtist.a1,MusicBrainzReleaseGroup.a1,MusicBrainzRecording.a1,MusicBrainzTrack.a1")
            .Respond("application/json", response);

        // Act
        var result = await _client.TryFindItemIdByExternalIdsAsync(
            ValidSettings.ToEmbySettings(),
            new Dictionary<string, string> { ["musicbrainz"] = "a1" },
            "music",
            "Shared title",
            null,
            default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }

    [TestCase(Mismatch, Mismatch, null)]
    [TestCase(Mismatch, Episode, "11")]
    [TestCase(Episode, Series, "22")]
    [TestCase(Series, Episode, "22")]
    [TestCase(Episode, Season, "11")]
    [TestCase(Season, Episode, "11")]
    [TestCase(Season, Mismatch, null)]
    [TestCase(Series, Series, "22")]
    [TestCase(Episode, EpisodeCopy, "11")]
    public async Task TryFindItemIdByExternalIdsAsync_ReturnsTheFirstBestMatch_WhenTvResultsShareAnId(
        string first,
        string second,
        string? expected)
    {
        // Arrange
        var response = $$"""{"Items":[{{first}},{{second}}]}""";
        _handler.Expect(HttpMethod.Get, "http://emby.local:8096/Items*")
            .WithQueryString("IncludeItemTypes", "Series,Season,Episode")
            .WithQueryString("AnyProviderIdEquals", "tmdb.42,imdb.tt123")
            .Respond("application/json", response);

        // Act
        var result = await _client.TryFindItemIdByExternalIdsAsync(
            ValidSettings.ToEmbySettings(),
            new Dictionary<string, string> { ["tmdb"] = "42", ["imdb"] = "tt123" },
            "tv",
            "Shared title",
            null,
            default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }

    [TestCase("Series", "tvdb", "Season 4", null)]
    [TestCase("Episode", "tvdb", "Season 4", null)]
    [TestCase("Episode", "imdb", "Another Show", null)]
    [TestCase("Series", "imdb", "breaking bad", "23")]
    [TestCase("Season", "tvdb", "Staffel 4", "23")]
    public async Task TryFindItemIdByExternalIdsAsync_NeedsTheTitleOfAShowOrEpisode_WhenNoImdbIdConfirmsIt(
        string type,
        string secondSource,
        string title,
        string? expected)
    {
        // Arrange
        var response = $$$"""
            {"Items":[{"Type":"{{{type}}}","Id":"23","Name":"Breaking Bad","ProviderIds":{"Tmdb":"1396"}}]}
            """;
        _handler.Expect(HttpMethod.Get, "http://emby.local:8096/Items*")
            .Respond("application/json", response);

        // Act
        var result = await _client.TryFindItemIdByExternalIdsAsync(
            ValidSettings.ToEmbySettings(),
            new Dictionary<string, string> { ["tmdb"] = "1396", [secondSource] = "tt1" },
            "tv",
            title,
            null,
            default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    public void GetVirtualFoldersAsync_ThrowsHttpRequestException_WhenFolderIsNull()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://emby.local:8096/Library/VirtualFolders/Query")
            .Respond("application/json", """{"Items":[null]}""");

        // Act
        var operation = () => _client.GetVirtualFoldersAsync(ValidSettings.ToEmbySettings(), default);

        // Assert
        Assert.That(operation, Throws.InstanceOf<HttpRequestException>());
    }

    [Test]
    public async Task BuildItemDeepLinkAsync_ReturnsNull_WhenMovieHasSameTmdbIdAsSeries()
    {
        // Arrange
        _handler.When(HttpMethod.Get, "http://emby.local:8096/Items*")
            .Respond("application/json", ItemsSearchJson);
        _handler.When(HttpMethod.Get, "http://emby.local:8096/System/Info")
            .Respond("application/json", SystemInfoJson);
        var server = new MediaServer
        {
            Name = "Emby",
            ProviderType = Constants.ProviderTypeName,
            Settings = new Dictionary<string, string>(ValidSettings)
        };

        // Act
        var link = await _integration.BuildItemDeepLinkAsync(
            server,
            new Dictionary<string, string> { ["tmdb"] = "27205" },
            "tv",
            "",
            "Inception").ConfigureAwait(false);

        // Assert
        Assert.That(link, Is.Null);
    }
}
