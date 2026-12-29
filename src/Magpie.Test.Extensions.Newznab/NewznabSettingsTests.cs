using System;
using System.Collections.Generic;

using Magpie.Extensions.Newznab;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Newznab;

[TestFixture]
public class NewznabSettingsTests
{
    [Test]
    public void Parse_Succeeds_WhenValidGenericSettingsProvided()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["baseUrl"] = "https://indexer.example.com",
            ["apiKey"] = "secret-123",
            ["apiPath"] = "/custom-api",
        };

        // Act
        var parsed = NewznabSettings.Parse(settings);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.BaseUrl, Is.EqualTo(new Uri("https://indexer.example.com/")));
            Assert.That(parsed.ApiKey, Is.EqualTo("secret-123"));
            Assert.That(parsed.ApiPath, Is.EqualTo("/custom-api"));
            Assert.That(parsed.EndpointUri, Is.EqualTo(new Uri("https://indexer.example.com/custom-api")));
        }
    }

    [Test]
    public void Parse_UsesPresetDefaultBaseUrl_WhenPresetBaseUrlOmitted()
    {
        // Arrange
        var preset = new NewznabPreset("nzbgeek", "NZBGeek", "https://api.nzbgeek.info");
        var settings = new Dictionary<string, string>
        {
            ["apiKey"] = "geek-key",
        };

        // Act
        var parsed = NewznabSettings.Parse(settings, preset);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.BaseUrl, Is.EqualTo(new Uri("https://api.nzbgeek.info/")));
            Assert.That(parsed.ApiKey, Is.EqualTo("geek-key"));
            Assert.That(parsed.ApiPath, Is.EqualTo("/api"));
            Assert.That(parsed.EndpointUri, Is.EqualTo(new Uri("https://api.nzbgeek.info/api")));
        }
    }

    [Test]
    public void Parse_UsesCustomBaseUrl_WhenPresetBaseUrlOverridden()
    {
        // Arrange
        var preset = new NewznabPreset("nzbgeek", "NZBGeek", "https://api.nzbgeek.info");
        var settings = new Dictionary<string, string>
        {
            ["baseUrl"] = "https://custom.geek.internal",
            ["apiKey"] = "geek-key",
        };

        // Act
        var parsed = NewznabSettings.Parse(settings, preset);

        // Assert
        Assert.That(parsed.BaseUrl, Is.EqualTo(new Uri("https://custom.geek.internal/")));
    }

    [Test]
    public void Parse_ThrowsArgumentException_WhenApiKeyMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["baseUrl"] = "https://api.nzbgeek.info",
        };

        // Act & Assert
        Assert.Throws<ArgumentException>(() => NewznabSettings.Parse(settings));
    }

    [Test]
    public void Parse_ThrowsArgumentException_WhenBaseUrlMissingAndNoPreset()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["apiKey"] = "secret",
        };

        // Act & Assert
        Assert.Throws<ArgumentException>(() => NewznabSettings.Parse(settings));
    }

    [Test]
    public void Parse_ThrowsArgumentException_WhenBaseUrlInvalid()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["baseUrl"] = "not-a-valid-url",
            ["apiKey"] = "secret",
        };

        // Act & Assert
        Assert.Throws<ArgumentException>(() => NewznabSettings.Parse(settings));
    }

    [Test]
    public void Parse_AppendsTrailingSlash_WhenBaseUrlLacksTrailingSlash()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["baseUrl"] = "https://indexer.example.com",
            ["apiKey"] = "secret",
        };

        // Act
        var parsed = NewznabSettings.Parse(settings);

        // Assert
        Assert.That(parsed.BaseUrl.AbsoluteUri, Is.EqualTo("https://indexer.example.com/"));
    }
}
