using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models;
using Magpie.Models.Enums;
using Magpie.Models.UI;
using Magpie.Sdk.Configuration;
using Magpie.Sdk.UI;

namespace Magpie.Extensions.Ldap;

internal sealed class LdapAdminUiProvider : IUIExtensionProvider, IAssetProvider, IExtensionSettingsSchemaProvider
{
    public IEnumerable<UIExtension> GetUIExtensions()
    {
        return [
        new UIExtension
        {
            Id = new Guid("0969786a-8f69-42e8-9c5e-714f655386fa"),
            ExtensionId = LdapExtension.ExtensionId,
            Name = "LDAP",
            Slot = "nav.admin",
            TagName = "magpie-nav-item",
            Attributes = new Dictionary<string, string>
            {
                ["label"] = "LDAP",
                ["href"] = "/admin/ext/ldap",
                ["icon"] = "identification-card"
            }
        },
        new UIExtension
        {
            Id = new Guid("b774ab2e-47ee-4c4a-8e7a-71775243a146"),
            ExtensionId = LdapExtension.ExtensionId,
            Name = "LDAP",
            Slot = "admin.route.ldap",
            TagName = "magpie-ldap-settings"
        },
        new UIExtension
        {
            Id = new Guid("d838fbe8-cc20-47cf-8d6d-874dac4d4c4d"),
            ExtensionId = LdapExtension.ExtensionId,
            Name = "LDAP",
            Slot = $"extension.settings.{GetType().Assembly.GetName().Name}.{LdapExtension.GroupName}",
            Modifier = nameof(UISlotModifier.Replace),
            TagName = "magpie-ldap-settings"
        }
    ];
    }

    public IEnumerable<Asset> ListAssets()
    {
        return [
        new Asset
        {
            Id = new Guid("e50fe817-431a-4e15-8d99-a951063db57e"),
            ExtensionId = LdapExtension.ExtensionId,
            Name = "LDAP settings",
            Kind = AssetKind.Script,
            RelativePath = "ldap-settings.js"
        }
    ];
    }

    public Task<Stream?> GetAssetStreamAsync(
        string relativePath,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(relativePath is "ldap-settings.js" or "metadata-settings.html"
            ? typeof(LdapAdminUiProvider).Assembly.GetManifestResourceStream(
                $"Magpie.Extensions.Ldap.Assets.{relativePath}")
            : null);
    }

    public IEnumerable<ExtensionSettingsGroupDefinition> GetSettingsGroups()
    {
        var fields = new (string Key, string Label, string Help, string? Default)[]
        {
            (
                "enabled",
                "Enable LDAP sign-in",
                "Enable sign-in after you configure and test the directory.",
                "false"),
            (
                "host",
                "LDAP host",
                "Enter a hostname without a URL scheme or port.",
                null),
            (
                "port",
                "Port",
                "The LDAPS port. Magpie validates the server certificate against the system trust store.",
                "636"),
            (
                "timeoutSeconds",
                "Timeout in seconds",
                "The time limit for one LDAP sign-in or connection test.",
                "30"),
            (
                "bindDn",
                "Bind DN",
                "The service account used to search the directory.",
                null),
            (
                "bindPassword",
                "Bind password",
                "Stored as a protected secret. Re-enter it to test a saved connection.",
                null),
            (
                "baseDn",
                "User search base DN",
                "The directory subtree that contains the users.",
                null),
            (
                "userFilter",
                "User filter",
                "An LDAP filter that selects accounts allowed to sign in.",
                "(objectClass=person)"),
            (
                "loginAttributes",
                "Login attributes",
                "Comma-separated attributes accepted at sign-in, such as uid,mail or sAMAccountName,userPrincipalName.",
                "uid,mail"),
            (
                "usernameAttribute",
                "Username attribute",
                "The attribute used as the Magpie username.",
                "uid"),
            (
                "idAttribute",
                "Stable identity attribute",
                "Use an immutable identifier, such as entryUUID or AD objectGUID. Binary values are supported.",
                "entryUUID"),
            (
                "emailAttribute",
                "Email attribute",
                "Leave empty to omit the email address.",
                "mail"),
            (
                "autoRegister",
                "Create accounts on first sign-in",
                "Create a Magpie account after LDAP authentication succeeds.",
                "true"),
            (
                "roleBaseDn",
                "Role search base DN",
                "Leave empty to test each role filter on the authenticated user. " +
                    "For a group subtree, include {username} or {dn} in each role filter.",
                null),
            (
                "viewerFilter",
                "Viewer binding",
                "LDAP filter for Viewer. Eligible users default to Viewer when no binding matches.",
                null),
            (
                "requesterFilter",
                "Requester binding",
                "LDAP filter for Requester. The highest matching role applies.",
                null),
            (
                "managerFilter",
                "Manager binding",
                "LDAP filter for Manager. Bindings are evaluated on each sign-in.",
                null),
            (
                "adminFilter",
                "Admin binding",
                "LDAP filter for Admin. AD nested membership filters are accepted as written.",
                null)
        };
        yield return new ExtensionSettingsGroupDefinition
        {
            ExtensionId = LdapExtension.ExtensionId,
            Name = LdapExtension.GroupName,
            SettingsSchema = [.. fields.Select(field => new SettingSchemaDefinition
            {
                Key = field.Key,
                DisplayName = field.Label,
                Description = field.Help,
                DefaultValue = field.Default,
                Secret = field.Key == "bindPassword",
                ProtectAtRest = field.Key == "bindPassword",
                Type = field.Key is "enabled" or "autoRegister" ? DataType.Boolean : DataType.String,
            })]
        };
    }
}
