using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using Magpie.Extensions.Plex;
using Magpie.Models;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Sdk.Caching;
using Magpie.Sdk.Integrations;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

using RichardSzalay.MockHttp;

namespace Magpie.Test.Extensions.Plex;

[TestFixture]
public class PlexMediaServerIntegrationTests
{
    private static readonly IReadOnlyDictionary<string, string> ValidSettings =
        new Dictionary<string, string>
        {
            ["host"] = "http://plex.local:32400",
            ["token"] = "test-token"
        };

    private const string IdentityJson =
        "{\"MediaContainer\":{\"size\":0,\"friendlyName\":\"Living Room\"," +
        "\"machineIdentifier\":\"test-machine-id-123\",\"version\":\"1.32.0\"}}";

    private const string SectionsJson =
        "{\"MediaContainer\":{\"size\":2,\"Directory\":[" +
        "{\"key\":\"1\",\"type\":\"movie\",\"title\":\"Movies\"}," +
        "{\"key\":\"2\",\"type\":\"show\",\"title\":\"TV Shows\"}]}}";

    private const string SearchHubsJson =
        "{\"MediaContainer\":{\"size\":1,\"Hub\":[{\"type\":\"movie\",\"title\":\"Movies\"," +
        "\"hubIdentifier\":\"movie\",\"size\":1,\"Metadata\":[{\"ratingKey\":\"217346\"," +
        "\"key\":\"/library/metadata/217346\",\"librarySectionID\":1,\"guid\":\"plex://movie/1\",\"type\":\"movie\"," +
        "\"title\":\"Iron Man\",\"year\":2008,\"Guid\":[{\"id\":\"imdb://tt0371746\"},{\"id\":\"tmdb://1726\"}]}]}]}}";

    private const string MoviesPath = "/data/movies";
    private const string TvPath = "/data/tv";

    private const string Mismatch =
        """{"type":"episode","ratingKey":"44","Guid":[{"id":"tmdb://42"},{"id":"imdb://tt999"}]}""";

    private const string Episode =
        """{"type":"episode","ratingKey":"11","guid":"tmdb://42","Guid":[{"id":"tmdb://42"}]}""";

    private const string EpisodeCopy =
        """{"type":"episode","ratingKey":"12","Guid":[{"id":"tmdb://42"}]}""";

    private const string Series =
        """{"type":"show","ratingKey":"22","Guid":[{"id":"tmdb://42"},{"id":"imdb://tt123"}]}""";

    private const string Season = """{"type":"season","ratingKey":"33","Guid":[{"id":"tmdb://42"}]}""";

    private List<string> _resolutionKeys = null!;
    private MockHttpMessageHandler _handler = null!;
    private PlexMediaServerIntegration _integration = null!;
    private IPlexClient _client = null!;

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
        _handler.When(HttpMethod.Get, "http://plex.local:32400/library/all*")
            .Respond("application/json", """{"MediaContainer":{"size":0}}""");
        _client = new PlexClient(new HttpClient(_handler, false), NullLogger<PlexClient>.Instance);
        _integration = new PlexMediaServerIntegration(
            cacheFactory.Object,
            NullLogger<PlexMediaServerIntegration>.Instance,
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
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/")
            .Respond("application/json", IdentityJson);
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/library/sections/all")
            .WithHeaders("X-Plex-Token", "test-token")
            .Respond("application/json", SectionsJson);

        // Act
        var result = await _integration.TestConnectionAsync(ValidSettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.None));
            Assert.That(result.Message, Is.EqualTo("Connected to Plex Living Room 1.32.0"));
        }
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsAuthenticationFailure_WhenUnauthorized()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/")
            .Respond("application/json", IdentityJson);
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/library/sections/all")
            .Respond(HttpStatusCode.Unauthorized);

        // Act
        var result = await _integration.TestConnectionAsync(ValidSettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Auth));
            Assert.That(result.Message, Is.EqualTo("Authentication required or invalid token"));
        }
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsAuthenticationFailure_WhenForbidden()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/")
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
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/").Respond(status);

        // Act
        var result = await _integration.TestConnectionAsync(ValidSettings).ConfigureAwait(false);

        // Assert
        Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Transient));
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsNetworkFailure_WhenRequestThrows()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/")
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
        var settings = new Dictionary<string, string> { ["token"] = "test-token" };

        // Act
        var result = await _integration.TestConnectionAsync(settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Fatal));
            Assert.That(result.Message, Is.EqualTo("Plex setting host is required."));
        }
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsFailure_WhenTokenIsMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string> { ["host"] = "http://plex.local:32400" };

        // Act
        var result = await _integration.TestConnectionAsync(settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailureKind, Is.EqualTo(ConfigurationFailureKind.Fatal));
            Assert.That(result.Message, Is.EqualTo("Plex setting token is required."));
        }
    }

    [Test]
    public async Task TestConnectionAsync_ReturnsFailure_WhenHostIsNotAbsoluteHttpUrl()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "not-a-url",
            ["token"] = "test-token"
        };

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
    public async Task RefreshForContentAsync_RefreshesAllLibraries_WhenNoMappingMatches()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/library/sections/all/refresh")
            .Respond(HttpStatusCode.OK);

        var server = new MediaServer
        {
            Id = Guid.NewGuid(),
            Name = "Plex",
            ProviderType = Constants.ProviderTypeName,
            Settings = new Dictionary<string, string>(ValidSettings),
            Enabled = true
        };

        // Act
        var result = await _integration.RefreshForContentAsync(
            server,
            new Dictionary<string, string>(),
            "movie",
            MoviesPath).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.True);
    }

    [TestCase("libraryMappings")]
    [TestCase("LibraryMappings")]
    public async Task RefreshForContentAsync_RefreshesMappedLibrary_WhenMappingMatchesContent(string mappingsKey)
    {
        // Arrange
        _handler.Expect(
                HttpMethod.Get,
                "http://plex.local:32400/library/sections/1/refresh")
            .Respond(HttpStatusCode.OK);

        var settings = new Dictionary<string, string>(ValidSettings)
        {
            [mappingsKey] =
                """[{"rootFolderPath":"bad\u0000path","contentType":"movie","serverLibraryId":"skip"},""" +
                "{\"rootFolderPath\":\"" + MoviesPath + "\",\"contentType\":\"movie\",\"serverLibraryId\":\"1\"}]"
        };

        var server = new MediaServer
        {
            Id = Guid.NewGuid(),
            Name = "Plex",
            ProviderType = Constants.ProviderTypeName,
            Settings = settings,
            Enabled = true
        };

        // Act
        var result = await _integration.RefreshForContentAsync(
            server,
            new Dictionary<string, string>(),
            "movie",
            MoviesPath).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.True);
    }

    [TestCase(HttpStatusCode.BadRequest)]
    [TestCase(HttpStatusCode.NotFound)]
    public async Task RefreshForContentAsync_ReturnsFalse_WhenServerReturnsClientError(HttpStatusCode status)
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/library/sections/all/refresh")
            .Respond(status);

        var server = new MediaServer
        {
            Id = Guid.NewGuid(),
            Name = "Plex",
            ProviderType = Constants.ProviderTypeName,
            Settings = new Dictionary<string, string>(ValidSettings),
            Enabled = true
        };

        // Act
        var result = await _integration.RefreshForContentAsync(
            server,
            new Dictionary<string, string>(),
            "movie",
            MoviesPath).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.False);
    }

    [Test]
    public async Task GetSectionsAsync_ReturnsSections_WhenTokenIsAccepted()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/library/sections/all")
            .Respond("application/json", SectionsJson);

        var parsed = ValidSettings.ToPlexSettings();

        // Act
        var sections = await _client.GetSectionsAsync(parsed, default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sections, Has.Count.EqualTo(2));
            Assert.That(sections[0].Key, Is.EqualTo("1"));
            Assert.That(sections[0].Title, Is.EqualTo("Movies"));
            Assert.That(sections[1].Key, Is.EqualTo("2"));
            Assert.That(sections[1].Title, Is.EqualTo("TV Shows"));
        }
    }

    [Test]
    public void GetSectionsAsync_ThrowsAuthenticationException_WhenTokenIsRejected()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/library/sections/all")
            .Respond(HttpStatusCode.Unauthorized);

        var parsed = ValidSettings.ToPlexSettings();

        // Act
        var operation = () => _client.GetSectionsAsync(parsed, default);

        // Assert
        Assert.That(operation, Throws.InstanceOf<PlexAuthenticationException>());
    }

    [Test]
    public void ToPlexSettings_Throws_WhenHostIsMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string> { ["token"] = "abc" };

        // Act
        var parse = () => settings.ToPlexSettings();

        // Assert
        Assert.That(parse, Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public void ToPlexSettings_Throws_WhenTokenIsMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string> { ["host"] = "http://localhost:32400" };

        // Act
        var parse = () => settings.ToPlexSettings();

        // Assert
        Assert.That(parse, Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public void ToPlexSettings_Throws_WhenHostIsNotAbsoluteHttpUrl()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "ftp://localhost:32400",
            ["token"] = "abc"
        };

        // Act
        var parse = () => settings.ToPlexSettings();

        // Assert
        Assert.That(parse, Throws.InstanceOf<ArgumentException>());
    }

    [TestCase("http://plex.local:32400", "http")]
    [TestCase("https://plex.local:32400", "https")]
    public void ToPlexSettings_ReturnsSettings_WhenHostUsesHttpOrHttps(string host, string expectedScheme)
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = host,
            ["token"] = "token123"
        };

        // Act
        var parsed = settings.ToPlexSettings();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.Host.Scheme, Is.EqualTo(expectedScheme));
            Assert.That(parsed.Token, Is.EqualTo("token123"));
        }
    }

    [Test]
    public void ToPlexSettings_AppendsTrailingSlash_WhenHostOmitsIt()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "http://plex.local:32400",
            ["token"] = "token123"
        };

        // Act
        var parsed = settings.ToPlexSettings();

        // Assert
        Assert.That(parsed.Host.AbsoluteUri, Is.EqualTo("http://plex.local:32400/"));
    }

    [Test]
    public void ProviderType_ReturnsPlex_WhenRead()
    {
        // Arrange

        // Act
        var providerType = _integration.ProviderType;

        // Assert
        Assert.That(providerType, Is.EqualTo("plex"));
    }

    [Test]
    public async Task TryFindItemIdByExternalIdsAsync_ReturnsItemId_WhenHappyPath()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .Respond("application/json", SearchHubsJson);

        var parsed = ValidSettings.ToPlexSettings();
        var externalIds = new Dictionary<string, string> { ["imdb"] = "tt0371746" };

        // Act
        var result = await _client.TryFindItemIdByExternalIdsAsync(
            parsed,
            externalIds,
            "movie",
            "Iron Man",
            null,
            default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo("/library/metadata/217346"));
    }

    [Test]
    public async Task TryFindItemIdByExternalIdsAsync_ScopesLookupToLibrary_WhenWithParentLibraryId()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .WithQueryString("sectionId", "1")
            .Respond("application/json", SearchHubsJson);

        var parsed = ValidSettings.ToPlexSettings();
        var externalIds = new Dictionary<string, string> { ["imdb"] = "tt0371746" };

        // Act
        var result = await _client.TryFindItemIdByExternalIdsAsync(
            parsed,
            externalIds,
            "movie",
            "Iron Man",
            "1",
            default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo("/library/metadata/217346"));
    }

    [TestCase("tvdb", "1726", "1")]
    [TestCase("tmdb", "1726", "2")]
    public async Task TryFindItemIdByExternalIdsAsync_ReturnsNoMatch_WhenProviderOrSectionDiffers(
        string provider,
        string id,
        string section)
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .Respond("application/json", SearchHubsJson);

        // Act
        var result = await _client.TryFindItemIdByExternalIdsAsync(
            ValidSettings.ToPlexSettings(),
            new Dictionary<string, string> { [provider] = id },
            "movie",
            "Iron Man",
            section,
            default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task TryFindItemIdByExternalIdsAsync_ReturnsNull_WhenNoMatches()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .Respond("application/json", "{\"MediaContainer\":{\"size\":0,\"Hub\":[]}}");

        var parsed = ValidSettings.ToPlexSettings();
        var externalIds = new Dictionary<string, string> { ["imdb"] = "tt9999999" };

        // Act
        var result = await _client.TryFindItemIdByExternalIdsAsync(
            parsed,
            externalIds,
            "movie",
            "Iron Man",
            null,
            default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.Null);
    }

    [TestCase(HttpStatusCode.InternalServerError, "")]
    [TestCase(HttpStatusCode.OK, "invalid json")]
    [TestCase(HttpStatusCode.OK, """{"MediaContainer":{"Hub":[null]}}""")]
    [TestCase(HttpStatusCode.OK, """{"MediaContainer":{"size":1}}""")]
    public void BuildItemDeepLinkAsync_Throws_WhenSearchRequestFails(HttpStatusCode status, string body)
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .Respond(status, "application/json", body);
        var server = new MediaServer
        {
            Name = "Plex",
            ProviderType = Constants.ProviderTypeName,
            Settings = new Dictionary<string, string>(ValidSettings)
        };

        // Act
        var lookup = _integration.BuildItemDeepLinkAsync(
            server,
            new Dictionary<string, string> { ["tmdb"] = "1726" },
            "movie",
            "",
            "Iron Man");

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
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .Respond("application/json", SearchHubsJson);
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/")
            .Respond(HttpStatusCode.InternalServerError);
        var server = new MediaServer
        {
            Name = "Plex",
            ProviderType = Constants.ProviderTypeName,
            Settings = new Dictionary<string, string>(ValidSettings)
        };

        // Act
        var operation = () => _integration.BuildItemDeepLinkAsync(
            server,
            new Dictionary<string, string> { ["tmdb"] = "1726" },
            "movie",
            "",
            "Iron Man");

        // Assert
        Assert.That(operation, Throws.InstanceOf<HttpRequestException>());
    }

    [Test]
    public async Task BuildItemDeepLinkAsync_ReturnsDetailsUrl_WhenMappedAndPresent()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .Respond("application/json", SearchHubsJson);
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/")
            .Respond("application/json", IdentityJson);

        var settings = new Dictionary<string, string>(ValidSettings)
        {
            ["libraryMappings"] =
                "[{\"rootFolderPath\":\"" + MoviesPath + "\",\"contentType\":\"movie\",\"serverLibraryId\":\"1\"}]"
        };

        var server = new MediaServer
        {
            Id = Guid.NewGuid(),
            Name = "Plex",
            ProviderType = Constants.ProviderTypeName,
            Settings = settings,
            Enabled = true
        };

        var externalIds = new Dictionary<string, string> { ["imdb"] = "tt0371746" };

        // Act
        var link = await _integration.BuildItemDeepLinkAsync(
            server,
            externalIds,
            "movie",
            MoviesPath,
            "Iron Man").ConfigureAwait(false);

        // Assert
        Assert.That(
            link?.AbsoluteUri,
            Is.EqualTo(
                "http://plex.local:32400/web/index.html#!/server/test-machine-id-123/details?key=%2Flibrary%2Fmetadata%2F217346"));
    }

    [Test]
    public async Task BuildItemDeepLinkAsync_ReturnsServerWideLink_WhenMappingsAreAbsentAndItemExists()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .Respond("application/json", SearchHubsJson);
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/")
            .Respond("application/json", IdentityJson);

        var server = new MediaServer
        {
            Id = Guid.NewGuid(),
            Name = "Plex",
            ProviderType = Constants.ProviderTypeName,
            Settings = new Dictionary<string, string>(ValidSettings),
            Enabled = true
        };

        var externalIds = new Dictionary<string, string> { ["imdb"] = "tt0371746" };

        // Act
        var link = await _integration.BuildItemDeepLinkAsync(
            server,
            externalIds,
            "movie",
            MoviesPath,
            "Iron Man").ConfigureAwait(false);

        // Assert
        Assert.That(
            link?.AbsoluteUri,
            Is.EqualTo(
                "http://plex.local:32400/web/index.html#!/server/test-machine-id-123/details?key=%2Flibrary%2Fmetadata%2F217346"));
    }

    [Test]
    public async Task BuildItemDeepLinkAsync_ReturnsNull_WhenExternalIdsAreEmpty()
    {
        // Arrange
        var server = new MediaServer
        {
            Id = Guid.NewGuid(),
            Name = "Plex",
            ProviderType = Constants.ProviderTypeName,
            Settings = new Dictionary<string, string>(ValidSettings),
            Enabled = true
        };

        // Act
        var link = await _integration.BuildItemDeepLinkAsync(
            server,
            new Dictionary<string, string>(),
            "movie",
            MoviesPath,
            "Iron Man").ConfigureAwait(false);

        // Assert
        Assert.That(link, Is.Null);
    }

    [Test]
    public async Task BuildItemDeepLinkAsync_ReturnsNull_WhenSettingsAreInvalid()
    {
        // Arrange
        var server = new MediaServer
        {
            Id = Guid.NewGuid(),
            Name = "Plex",
            ProviderType = Constants.ProviderTypeName,
            Settings = new Dictionary<string, string> { ["host"] = "not-a-valid-uri" },
            Enabled = true
        };

        // Act
        var link = await _integration.BuildItemDeepLinkAsync(
            server,
            new Dictionary<string, string> { ["imdb"] = "tt0371746" },
            "movie",
            MoviesPath,
            "Iron Man").ConfigureAwait(false);

        // Assert
        Assert.That(link, Is.Null);
    }

    [Test]
    public void SettingsSchema_ReturnsExpectedKeys_WhenRead()
    {
        // Arrange

        // Act
        var schema = _integration.SettingsSchema;

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(schema, Has.Count.EqualTo(3));
            Assert.That(schema[0].Key, Is.EqualTo("host"));
            Assert.That(schema[1].Key, Is.EqualTo("token"));
            Assert.That(schema[2].Key, Is.EqualTo("libraryMappings"));
        }
    }

    [Test]
    public async Task ValidateSettingsAsync_ReturnsNoIssues_WhenSettingsAreValid()
    {
        // Arrange

        // Act
        var result = await _integration.ValidateSettingsAsync(ValidSettings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.True);
            Assert.That(result.Issues, Is.Empty);
        }
    }

    [TestCase("ftp://invalid-scheme")]
    [TestCase("not-a-uri")]
    public async Task ValidateSettingsAsync_ReturnsHostIssue_WhenHostIsInvalid(string badHost)
    {
        // Arrange
        var settings = new Dictionary<string, string> { ["host"] = badHost };

        // Act
        var result = await _integration.ValidateSettingsAsync(settings).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Issues, Has.Count.EqualTo(1));
            Assert.That(result.Issues[0].Key, Is.EqualTo("host"));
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
            Assert.Throws<ArgumentException>(() => settings.ToPlexSettings());
        }
    }

    [TestCase("tv", "Original")]
    [TestCase("movie", "Corrected")]
    public async Task BuildItemDeepLinkAsync_CachesMissesSeparately_WhenSearchContextChanges(
        string contentType,
        string title)
    {
        // Arrange
        _handler.When(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .Respond("application/json", """{"MediaContainer":{"Hub":[]}}""");
        var server = new MediaServer
        {
            Name = "Plex",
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

    [Test]
    public void GetSectionsAsync_ThrowsHttpRequestException_WhenSectionIsNull()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/library/sections/all")
            .Respond("application/json", """{"MediaContainer":{"size":1,"Directory":[null]}}""");

        // Act
        var operation = () => _client.GetSectionsAsync(ValidSettings.ToPlexSettings(), default);

        // Assert
        Assert.That(operation, Throws.InstanceOf<HttpRequestException>());
    }

    [TestCase(Mismatch, Mismatch, null)]
    [TestCase(Mismatch, Episode, "/library/metadata/11")]
    [TestCase(Episode, Series, "/library/metadata/22")]
    [TestCase(Series, Episode, "/library/metadata/22")]
    [TestCase(Episode, Season, "/library/metadata/11")]
    [TestCase(Season, Episode, "/library/metadata/11")]
    [TestCase(Season, Mismatch, null)]
    [TestCase(Series, Series, "/library/metadata/22")]
    [TestCase(Episode, EpisodeCopy, "/library/metadata/11")]
    public async Task TryFindItemIdByExternalIdsAsync_ReturnsTheFirstBestMatch_WhenTvResultsShareAnId(
        string first,
        string second,
        string? expected)
    {
        // Arrange
        var response = $$$"""{"MediaContainer":{"Hub":[{"Metadata":[{{{first}}},{{{second}}}]}]}}""";
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .Respond("application/json", response);

        // Act
        var result = await _client.TryFindItemIdByExternalIdsAsync(
            ValidSettings.ToPlexSettings(),
            new Dictionary<string, string> { ["tmdb"] = "42", ["imdb"] = "tt123" },
            "tv",
            "Shared title",
            null,
            default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }

    [TestCase("musicbrainz", "a74b1b7f", "mbid://a74b1b7f", "music", "artist")]
    [TestCase("tvdb", "121361", "tvdb://121361", "tv", "show")]
    [TestCase("tvdb", "121361", "com.plexapp.agents.thetvdb://121361?lang=en", "tv", "show")]
    [TestCase("tmdb", "1726", "com.plexapp.agents.themoviedb://1726?lang=en", "movie", "movie")]
    [TestCase("imdb", "tt0371746", "com.plexapp.agents.imdb://tt0371746?lang=en", "movie", "movie")]
    public async Task TryFindItemIdByExternalIdsAsync_FindsTheItem_WhenPlexNamesTheProviderDifferently(
        string source,
        string id,
        string guid,
        string contentType,
        string type)
    {
        // Arrange
        var response = $$$"""
            {"MediaContainer":{"Hub":[{"Metadata":[{"type":"{{{type}}}","ratingKey":"7","guid":"{{{guid}}}"}]}]}}
            """;
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .WithQueryString("limit", "100")
            .Respond("application/json", response);

        // Act
        var result = await _client.TryFindItemIdByExternalIdsAsync(
            ValidSettings.ToPlexSettings(),
            new Dictionary<string, string> { [source] = id },
            contentType,
            "Title",
            null,
            default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo("/library/metadata/7"));
    }

    [TestCase(null, "http://plex.local:32400/library/all")]
    [TestCase("7", "http://plex.local:32400/library/sections/7/all")]
    public async Task TryFindItemIdByExternalIdsAsync_FindsTheEpisode_WhenTheSearchLeavesItOut(
        string? library,
        string expectedUrl)
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .Respond("application/json", """{"MediaContainer":{"size":1,"Hub":[{"type":"episode","size":0}]}}""");
        _handler.Expect(HttpMethod.Get, expectedUrl)
            .WithExactQueryString("type=4&includeGuids=1&title=Episode%201")
            .Respond(
                "application/json",
                """
                {"MediaContainer":{"size":2,"Metadata":[
                {"type":"episode","ratingKey":"41","Guid":[{"id":"tvdb://1"}]},
                {"type":"episode","ratingKey":"42","Guid":[{"id":"tvdb://2"}]}]}}
                """);

        // Act
        var result = await _client.TryFindItemIdByExternalIdsAsync(
            ValidSettings.ToPlexSettings(),
            new Dictionary<string, string> { ["tvdb"] = "2" },
            "tv",
            "Episode 1",
            library,
            default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo("/library/metadata/42"));
    }

    [TestCase(null, "http://plex.local:32400/library/all")]
    [TestCase("7", "http://plex.local:32400/library/sections/7/all")]
    public async Task TryFindItemIdByExternalIdsAsync_FindsTheSeason_WhenTheSearchReturnsNone(
        string? library,
        string expectedUrl)
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .Respond("application/json", """{"MediaContainer":{"size":1,"Hub":[{"type":"show","size":0}]}}""");
        _handler.Expect(HttpMethod.Get, expectedUrl)
            .WithExactQueryString("type=4&includeGuids=1&title=Season%201")
            .Respond("application/json", """{"MediaContainer":{"size":0}}""");
        _handler.Expect(HttpMethod.Get, expectedUrl)
            .WithExactQueryString("type=3&includeGuids=1")
            .Respond(
                "application/json",
                """
                {"MediaContainer":{"size":2,"Metadata":[
                {"type":"season","ratingKey":"33","Guid":[{"id":"tvdb://30272"}]},
                {"type":"season","ratingKey":"34","Guid":[{"id":"tvdb://40719"}]}]}}
                """);

        // Act
        var result = await _client.TryFindItemIdByExternalIdsAsync(
            ValidSettings.ToPlexSettings(),
            new Dictionary<string, string> { ["tvdb"] = "30272" },
            "tv",
            "Season 1",
            library,
            default).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.EqualTo("/library/metadata/33"));
    }

    [Test]
    public async Task TryFindItemIdByExternalIdsAsync_ReadsNoSeasons_WhenTheItemHasAnImdbId()
    {
        // Arrange
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .Respond("application/json", """{"MediaContainer":{"size":0}}""");
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/library/all")
            .WithExactQueryString("type=4&includeGuids=1&title=Pilot")
            .Respond("application/json", """{"MediaContainer":{"size":0}}""");
        var seasons = _handler.Expect(HttpMethod.Get, "http://plex.local:32400/library/all")
            .WithExactQueryString("type=3&includeGuids=1")
            .Respond("application/json", """{"MediaContainer":{"size":0}}""");

        // Act
        await _client.TryFindItemIdByExternalIdsAsync(
            ValidSettings.ToPlexSettings(),
            new Dictionary<string, string> { ["tvdb"] = "30272", ["imdb"] = "tt1" },
            "tv",
            "Pilot",
            null,
            default).ConfigureAwait(false);

        // Assert
        Assert.That(_handler.GetMatchCount(seasons), Is.Zero);
    }

    [Test]
    public async Task BuildItemDeepLinkAsync_ReturnsNull_WhenMovieHasSameTmdbIdAsSeries()
    {
        // Arrange
        _handler.When(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .Respond("application/json", SearchHubsJson);
        _handler.When(HttpMethod.Get, "http://plex.local:32400/")
            .Respond("application/json", IdentityJson);
        var server = new MediaServer
        {
            Name = "Plex",
            ProviderType = Constants.ProviderTypeName,
            Settings = new Dictionary<string, string>(ValidSettings)
        };

        // Act
        var link = await _integration.BuildItemDeepLinkAsync(
            server,
            new Dictionary<string, string> { ["tmdb"] = "1726" },
            "tv",
            "",
            "Iron Man").ConfigureAwait(false);

        // Assert
        Assert.That(link, Is.Null);
    }

    [Test]
    public async Task BuildItemDeepLinkAsync_ReturnsShowDetails_WhenSearchHubContainsDirectory()
    {
        // Arrange
        const string shows = """
            {"MediaContainer":{"Hub":[{"type":"show","Directory":[
                {"type":"show","ratingKey":"42","key":"/library/metadata/42/children","Guid":[{"id":"tmdb://1726"}]}
            ]}]}}
            """;
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/hubs/search*")
            .Respond("application/json", shows);
        _handler.Expect(HttpMethod.Get, "http://plex.local:32400/")
            .Respond("application/json", IdentityJson);
        var server = new MediaServer
        {
            Name = "Plex",
            ProviderType = Constants.ProviderTypeName,
            Settings = new Dictionary<string, string>(ValidSettings)
        };

        // Act
        var link = await _integration.BuildItemDeepLinkAsync(
            server,
            new Dictionary<string, string> { ["tmdb"] = "1726" },
            "tv",
            "",
            "Series").ConfigureAwait(false);

        // Assert
        Assert.That(
            link?.AbsoluteUri,
            Is.EqualTo(
                "http://plex.local:32400/web/index.html#!/server/test-machine-id-123/details?key=" +
                "%2Flibrary%2Fmetadata%2F42"));
    }
}
