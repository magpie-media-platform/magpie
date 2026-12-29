using System;
using System.Collections.Generic;

using Magpie.Extensions.Sabnzbd;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Sabnzbd;

[TestFixture]
public sealed class SabnzbdSettingsTests
{
    [Test]
    public void Parse_ReturnsConfiguredSettings_WhenAllValuesProvided()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "http://localhost:8070",
            ["apiKey"] = "test-secret-api-key",
            ["category"] = "tv",
            ["paused"] = "true",
            ["priority"] = "2",
        };

        // Act
        var result = SabnzbdSettings.Parse(settings);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Host, Is.EqualTo(new Uri("http://localhost:8070/")));
            Assert.That(result.ApiKey, Is.EqualTo("test-secret-api-key"));
            Assert.That(result.Category, Is.EqualTo("tv"));
            Assert.That(result.AddPaused, Is.True);
            Assert.That(result.Priority, Is.EqualTo(2));
        }
    }

    [Test]
    public void Parse_AppliesDefaultValues_WhenOptionalFieldsOmitted()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "https://sabnzbd.local:9090/",
            ["apiKey"] = "key123",
        };

        // Act
        var result = SabnzbdSettings.Parse(settings);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Host, Is.EqualTo(new Uri("https://sabnzbd.local:9090/")));
            Assert.That(result.ApiKey, Is.EqualTo("key123"));
            Assert.That(result.Category, Is.EqualTo("magpie"));
            Assert.That(result.AddPaused, Is.False);
            Assert.That(result.Priority, Is.EqualTo(0));
        }
    }

    [Test]
    public void Parse_ParsesCaseInsensitiveKeys_WhenKeysHaveMixedCasing()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["HOST"] = "http://127.0.0.1:8080",
            ["APIKEY"] = "my-key",
            ["CATEGORY"] = "movies",
            ["PAUSED"] = "1",
            ["PRIORITY"] = "-1",
        };

        // Act
        var result = SabnzbdSettings.Parse(settings);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Host, Is.EqualTo(new Uri("http://127.0.0.1:8080/")));
            Assert.That(result.ApiKey, Is.EqualTo("my-key"));
            Assert.That(result.Category, Is.EqualTo("movies"));
            Assert.That(result.AddPaused, Is.True);
            Assert.That(result.Priority, Is.EqualTo(-1));
        }
    }

    [Test]
    public void Parse_ThrowsArgumentException_WhenHostIsMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["apiKey"] = "key123",
        };

        // Act & Assert
        Assert.Throws<ArgumentException>(() => SabnzbdSettings.Parse(settings));
    }

    [TestCase("not-a-valid-uri")]
    [TestCase("ftp://sabnzbd.example.com")]
    [TestCase("")]
    [TestCase("   ")]
    public void Parse_ThrowsArgumentException_WhenHostIsInvalid(string invalidHost)
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = invalidHost,
            ["apiKey"] = "key123",
        };

        // Act & Assert
        Assert.Throws<ArgumentException>(() => SabnzbdSettings.Parse(settings));
    }

    [Test]
    public void Parse_ThrowsArgumentException_WhenApiKeyIsMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "http://localhost:8080",
        };

        // Act & Assert
        Assert.Throws<ArgumentException>(() => SabnzbdSettings.Parse(settings));
    }

    [Test]
    public void Parse_ThrowsArgumentNullException_WhenSettingsNull()
    {
        // Arrange

        // Act & Assert
        Assert.Throws<ArgumentNullException>(() => SabnzbdSettings.Parse(null!));
    }
}
