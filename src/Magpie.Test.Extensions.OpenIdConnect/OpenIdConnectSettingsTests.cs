using Magpie.Extensions.OpenIdConnect;
using Magpie.Models.Enums;

using NUnit.Framework;

namespace Magpie.Test.Extensions.OpenIdConnect;

[TestFixture]
public sealed class OpenIdConnectSettingsTests
{
    private readonly OpenIdConnectSettings _settings = new()
    {
        Enabled = true,
        DisplayName = "Authelia",
        Authority = "https://auth.example.test",
        ClientId = "magpie",
        ClientSecret = "client-secret",
        Scopes = "profile groups",
        UsernameClaim = "preferred_username",
        EmailClaim = "email",
        RoleClaim = "groups",
        RequesterValues = "requesters",
        ManagerValues = "managers, editors",
        AdminValues = "admins",
        AutoRegister = true
    };

    [TestCase(new string[0], Role.Viewer)]
    [TestCase(new[] { "unrelated" }, Role.Viewer)]
    [TestCase(new[] { "ADMINS" }, Role.Viewer)]
    [TestCase(new[] { "requesters" }, Role.Requester)]
    [TestCase(new[] { "editors", "requesters" }, Role.Manager)]
    [TestCase(new[] { "requesters", "admins", "managers" }, Role.Admin)]
    public void ResolveRole_ReturnsHighestBoundRoleOrViewer_WhenClaimValuesAreGiven(
        string[] claimValues,
        Role expected)
    {
        // Act
        var role = _settings.ResolveRole(claimValues);

        // Assert
        Assert.That(role, Is.EqualTo(expected));
    }

    [Test]
    public void ScopeList_AddsOpenIdScope_WhenScopesOmitIt()
    {
        // Act
        var scopes = _settings.ScopeList();

        // Assert
        Assert.That(scopes, Is.EqualTo(["profile", "groups", "openid"]));
    }

    [TestCase(true, "https://auth.example.test", "magpie", "client-secret", true)]
    [TestCase(false, "https://auth.example.test", "magpie", "client-secret", false)]
    [TestCase(true, "http://auth.example.test", "magpie", "client-secret", false)]
    [TestCase(true, "auth.example.test", "magpie", "client-secret", false)]
    [TestCase(true, @"https:\\auth.example.test", "magpie", "client-secret", false)]
    [TestCase(true, @"https:\/auth.example.test", "magpie", "client-secret", false)]
    [TestCase(true, "https://auth.example.test", "", "client-secret", false)]
    [TestCase(true, "https://auth.example.test", "magpie", "", false)]
    public void IsUsable_RequiresEnabledHttpsClient_WhenSettingsAreRead(
        bool enabled,
        string authority,
        string clientId,
        string clientSecret,
        bool expected)
    {
        // Arrange
        var settings = _settings with
        {
            Enabled = enabled,
            Authority = authority,
            ClientId = clientId,
            ClientSecret = clientSecret
        };

        // Act
        var usable = settings.IsUsable;

        // Assert
        Assert.That(usable, Is.EqualTo(expected));
    }
}
