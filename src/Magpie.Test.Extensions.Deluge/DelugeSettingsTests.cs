using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

using Magpie.Extensions.Deluge;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Deluge;

[TestFixture]
public class DelugeSettingsTests
{
    [TestCase("true", true)]
    [TestCase("True", true)]
    [TestCase("TRUE", true)]
    [TestCase("1", true)]
    [TestCase("false", false)]
    [TestCase("False", false)]
    [TestCase("FALSE", false)]
    [TestCase("0", false)]
    public void Parse_AddPaused_WhenPausedUsesBooleanLexeme(string paused, bool expected)
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "http://localhost:8112",
            ["password"] = "secret",
            ["paused"] = paused
        };

        // Act
        var parsed = DelugeSettings.Parse(settings);

        // Assert
        Assert.That(parsed.AddPaused, Is.EqualTo(expected));
    }

    [TestCase("http://localhost:8112", "http://localhost:8112/json")]
    [TestCase("http://localhost:8112/", "http://localhost:8112/json")]
    [TestCase("http://localhost:8112/json", "http://localhost:8112/json")]
    [TestCase("http://proxy.local:8080/deluge", "http://proxy.local:8080/deluge/json")]
    public void Parse_NormalizedJsonUri_WhenHostProvided(string host, string expectedUri)
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = host,
            ["password"] = "secret"
        };

        // Act
        var parsed = DelugeSettings.Parse(settings);

        // Assert
        Assert.That(parsed.Host.AbsoluteUri, Is.EqualTo(expectedUri));
    }

    [Test]
    public void Parse_DefaultLabel_WhenUnset()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "http://localhost:8112",
            ["password"] = "secret"
        };

        // Act
        var parsed = DelugeSettings.Parse(settings);

        // Assert
        Assert.That(parsed.Label, Is.EqualTo("magpie"));
    }

    [Test]
    public void Parse_CustomLabelAndDirectory_WhenSpecified()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "http://localhost:8112",
            ["password"] = "secret",
            ["label"] = "movies",
            ["downloadDirectory"] = "/downloads/completed"
        };

        // Act
        var parsed = DelugeSettings.Parse(settings);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.Label, Is.EqualTo("movies"));
            Assert.That(parsed.DownloadDirectory, Is.EqualTo("/downloads/completed"));
        }
    }

    [Test]
    public void Parse_ThrowsValidationException_WhenHostIsMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["password"] = "secret"
        };

        // Act & Assert
        Assert.Throws<ValidationException>(() => DelugeSettings.Parse(settings));
    }

    [Test]
    public void Parse_ThrowsValidationException_WhenPasswordIsMissing()
    {
        // Arrange
        var settings = new Dictionary<string, string>
        {
            ["host"] = "http://localhost:8112"
        };

        // Act & Assert
        Assert.Throws<ValidationException>(() => DelugeSettings.Parse(settings));
    }
}
