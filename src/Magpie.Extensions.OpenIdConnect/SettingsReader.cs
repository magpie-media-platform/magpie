using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Sdk.Security;
using Magpie.Sdk.Services;

namespace Magpie.Extensions.OpenIdConnect;

internal sealed class SettingsReader(ISettingsService settingsService, IDataProtectionProvider protector)
{
    public async Task<OpenIdConnectSettings> ReadAsync(CancellationToken cancellationToken)
    {
        var group = await settingsService
            .GetExtensionGroupAsync(Constants.ExtensionId, Constants.GroupName, cancellationToken)
            .ConfigureAwait(false);
        var values = group?.Group.Settings.ToDictionary(setting => setting.Key, setting => setting.Value)
            ?? new Dictionary<string, string>();
        var (secret, secretProblem) = ReadSecret(values.GetValueOrDefault("clientSecret") ?? string.Empty);
        return new OpenIdConnectSettings
        {
            Enabled = ReadBoolean(values, "enabled", false),
            DisplayName = Read(values, "displayName", "OpenID Connect"),
            Authority = Read(values, "authority").TrimEnd('/'),
            ClientId = Read(values, "clientId"),
            ClientSecret = secret,
            SecretProblem = secretProblem,
            Scopes = Read(values, "scopes", "openid profile email groups"),
            UsernameClaim = Read(values, "usernameClaim", "preferred_username"),
            EmailClaim = values.TryGetValue("emailClaim", out var emailClaim) ? emailClaim.Trim() : "email",
            RoleClaim = Read(values, "roleClaim", "groups"),
            RequesterValues = Read(values, "requesterValues"),
            ManagerValues = Read(values, "managerValues"),
            AdminValues = Read(values, "adminValues"),
            AutoRegister = ReadBoolean(values, "autoRegister", true)
        };
    }

    private static string Read(IReadOnlyDictionary<string, string> values, string key, string fallback = "")
    {
        return values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;
    }

    private static bool ReadBoolean(IReadOnlyDictionary<string, string> values, string key, bool defaultValue)
    {
        if (!values.TryGetValue(key, out var value))
        {
            return defaultValue;
        }

        return value.Trim() == "1" || (bool.TryParse(value, out var parsed) && parsed);
    }

    private (string Secret, string? Problem) ReadSecret(string stored)
    {
        if (stored.Length == 0)
        {
            return (string.Empty, null);
        }

        if (!protector.TryGetKeyId(stored, out _))
        {
            return (
                string.Empty,
                "The stored client secret is not encrypted. Save it again on the OpenID Connect page.");
        }

        try
        {
            return (protector.Unprotect(stored), null);
        }
        catch (InvalidOperationException)
        {
            return (
                string.Empty,
                "The stored client secret cannot be decrypted. Save it again on the OpenID Connect page.");
        }
    }
}
