using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Sdk.Security;
using Magpie.Sdk.Services;

namespace Magpie.Extensions.Ldap;

internal sealed record LdapSettings
{
    public bool AutoRegister { get; set; } = true;

    public required string Host { get; set; }

    public int Port { get; set; } = 636;

    public required string BindDn { get; set; }

    public required string BindPassword { get; set; }

    public required string BaseDn { get; set; }

    public required string UserFilter { get; set; }

    public required string LoginAttributes { get; set; }

    public required string UsernameAttribute { get; set; }

    public required string IdAttribute { get; set; }

    public required string EmailAttribute { get; set; }

    public required string ViewerFilter { get; set; }

    public required string RequesterFilter { get; set; }

    public required string ManagerFilter { get; set; }

    public required string AdminFilter { get; set; }

    public required string RoleBaseDn { get; set; }

    public int TimeoutSeconds { get; set; } = 30;

    public static async Task<string?> FindSavedProblemAsync(
        ISettingsService settingsService,
        CancellationToken cancellationToken)
    {
        var saved = await ReadEnabledAsync(settingsService, cancellationToken).ConfigureAwait(false);
        return saved?.FindProblem();
    }

    public static async Task<LdapSettings?> LoadEnabledAsync(
        ISettingsService settingsService,
        IDataProtectionProvider protector,
        CancellationToken cancellationToken)
    {
        var settings = await ReadEnabledAsync(settingsService, cancellationToken).ConfigureAwait(false);
        if (settings?.BindPassword.Length > 0)
        {
            if (!protector.TryGetKeyId(settings.BindPassword, out _))
            {
                throw new InvalidOperationException("Save the LDAP bind password again to encrypt it.");
            }

            settings.BindPassword = protector.Unprotect(settings.BindPassword);
        }

        return settings;
    }

    public static LdapSettings Parse(IReadOnlyDictionary<string, string> values)
    {
        return new LdapSettings
        {
            AutoRegister = ReadBoolean(values, "autoRegister", "true"),
            Host = Read(values, "host"),
            Port = ReadNumber(values, "port", "636"),
            BindDn = Read(values, "bindDn"),
            BindPassword = values.GetValueOrDefault("bindPassword") ?? string.Empty,
            BaseDn = Read(values, "baseDn"),
            UserFilter = Read(values, "userFilter", "(objectClass=person)"),
            LoginAttributes = Read(values, "loginAttributes", "uid,mail"),
            UsernameAttribute = Read(values, "usernameAttribute", "uid"),
            IdAttribute = Read(values, "idAttribute", "entryUUID"),
            EmailAttribute = Read(values, "emailAttribute", "mail"),
            ViewerFilter = Read(values, "viewerFilter"),
            RequesterFilter = Read(values, "requesterFilter"),
            ManagerFilter = Read(values, "managerFilter"),
            AdminFilter = Read(values, "adminFilter"),
            RoleBaseDn = Read(values, "roleBaseDn"),
            TimeoutSeconds = ReadNumber(values, "timeoutSeconds", "30")
        };
    }

    public void Validate()
    {
        if (FindProblem() is { } problem)
        {
            throw new ArgumentException(problem);
        }
    }

    public string? FindProblem()
    {
        if (Uri.CheckHostName(Host) == UriHostNameType.Unknown)
        {
            return "Enter the LDAP host as a name or address, without a scheme or port.";
        }

        if (Port is < 1 or > 65535)
        {
            return "The LDAP port must be a number from 1 to 65535.";
        }

        if (TimeoutSeconds is < 1 or > 3600)
        {
            return "The LDAP timeout must be a whole number of seconds from 1 to 3600.";
        }

        if (string.IsNullOrWhiteSpace(BaseDn) || string.IsNullOrWhiteSpace(UserFilter) ||
            string.IsNullOrWhiteSpace(BindDn) || string.IsNullOrEmpty(BindPassword))
        {
            return "Set the LDAP bind credentials, base DN, and user filter.";
        }

        if (new[] { UserFilter, ViewerFilter, RequesterFilter, ManagerFilter, AdminFilter }
            .Any(filter => filter.Length > 0 && !IsOneExpression(filter)))
        {
            return "Enter each LDAP filter as one expression in parentheses.";
        }

        if (RoleBaseDn.Length > 0 && new[] { ViewerFilter, RequesterFilter, ManagerFilter, AdminFilter }
            .Any(filter => filter.Length > 0 && !filter.Contains("{dn}", StringComparison.Ordinal) &&
                !filter.Contains("{username}", StringComparison.Ordinal)))
        {
            return "Each group search filter must include {dn} or {username}.";
        }

        foreach (var attribute in LoginAttributes.Split(',', StringSplitOptions.TrimEntries)
            .Concat([UsernameAttribute, IdAttribute, EmailAttribute]).Where(attribute => attribute.Length > 0))
        {
            if (!Regex.IsMatch(
                attribute,
                @"\A(?:[a-zA-Z][a-zA-Z0-9-]*|[0-9]+(?:\.[0-9]+)+)(?:;[a-zA-Z0-9-]+)*\z",
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(1)))
            {
                return "An LDAP attribute name is invalid.";
            }
        }

        var loginAttributes = LoginAttributes.Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (loginAttributes.Length == 0 ||
            string.IsNullOrWhiteSpace(UsernameAttribute) ||
            string.IsNullOrWhiteSpace(IdAttribute))
        {
            return "Set the login, username, and stable identity attributes.";
        }

        return null;
    }

    private static bool IsOneExpression(string filter)
    {
        var depth = 0;
        for (var index = 0; index < filter.Length; index++)
        {
            depth += filter[index] switch
            {
                '(' => 1,
                ')' => -1,
                _ => 0
            };
            if (depth <= 0 && index < filter.Length - 1)
            {
                return false;
            }
        }

        return filter[0] == '(' && depth == 0;
    }

    private static async Task<LdapSettings?> ReadEnabledAsync(
        ISettingsService settingsService,
        CancellationToken cancellationToken)
    {
        var group = await settingsService.GetExtensionGroupAsync(
            LdapExtension.ExtensionId,
            LdapExtension.GroupName,
            cancellationToken).ConfigureAwait(false);
        var values = group?.Group.Settings.ToDictionary(setting => setting.Key, setting => setting.Value);
        return values is not null && ReadBoolean(values, "enabled", "false") ? Parse(values) : null;
    }

    private static bool ReadBoolean(IReadOnlyDictionary<string, string> values, string key, string fallback)
    {
        var value = Read(values, key, fallback);
        return value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static int ReadNumber(IReadOnlyDictionary<string, string> values, string key, string fallback)
    {
        var value = Read(values, key, fallback);
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : 0;
    }

    private static string Read(IReadOnlyDictionary<string, string> values, string key, string fallback = "")
    {
        return values.TryGetValue(key, out var value) ? value.Trim() : fallback;
    }
}
