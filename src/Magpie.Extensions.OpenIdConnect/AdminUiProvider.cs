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

namespace Magpie.Extensions.OpenIdConnect;

internal sealed class AdminUiProvider : IUIExtensionProvider, IAssetProvider, IExtensionSettingsSchemaProvider
{
    private const string ScriptPath = "openid-connect-settings.js";
    private const string TemplatePath = "metadata-settings.html";

    public IEnumerable<UIExtension> GetUIExtensions()
    {
        return [
        new UIExtension
        {
            Id = new Guid("7629844c-ce80-460f-b061-b8d3df7c0393"),
            ExtensionId = Constants.ExtensionId,
            Name = "OpenID Connect",
            Slot = "nav.admin",
            TagName = "magpie-nav-item",
            Attributes = new Dictionary<string, string>
            {
                ["label"] = "OpenID Connect",
                ["href"] = "/admin/ext/openid-connect",
                ["icon"] = "sign-in"
            }
        },
        new UIExtension
        {
            Id = new Guid("f87757a4-34e5-4e24-a54a-90503d7c1a89"),
            ExtensionId = Constants.ExtensionId,
            Name = "OpenID Connect",
            Slot = "admin.route.openid-connect",
            TagName = "magpie-openid-connect-settings"
        },
        new UIExtension
        {
            Id = new Guid("4a5880ed-41a0-4063-baf0-534eba06d81f"),
            ExtensionId = Constants.ExtensionId,
            Name = "OpenID Connect",
            Slot = $"extension.settings.{typeof(AdminUiProvider).Assembly.GetName().Name}.{Constants.GroupName}",
            Modifier = nameof(UISlotModifier.Replace),
            TagName = "magpie-openid-connect-settings"
        }
    ];
    }

    public IEnumerable<Asset> ListAssets()
    {
        return [
        new Asset
        {
            Id = new Guid("cdf54c95-3a0d-496e-90c0-e58c02b99b4e"),
            ExtensionId = Constants.ExtensionId,
            Name = "OpenID Connect settings",
            Kind = AssetKind.Script,
            RelativePath = ScriptPath
        }
    ];
    }

    public Task<Stream?> GetAssetStreamAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(relativePath is ScriptPath or TemplatePath
            ? typeof(AdminUiProvider).Assembly.GetManifestResourceStream(
                $"Magpie.Extensions.OpenIdConnect.Assets.{relativePath}")
            : null);
    }

    public IEnumerable<ExtensionSettingsGroupDefinition> GetSettingsGroups()
    {
        var fields = new (string Key, string Label, string? Default, DataType Type)[]
        {
            ("enabled", "Enable OpenID Connect sign-in", "false", DataType.Boolean),
            ("displayName", "Button label", "OpenID Connect", DataType.String),
            ("authority", "Issuer URL", null, DataType.String),
            ("clientId", "Client ID", null, DataType.String),
            ("clientSecret", "Client secret", null, DataType.String),
            ("scopes", "Scopes", "openid profile email groups", DataType.String),
            ("usernameClaim", "Username claim", "preferred_username", DataType.String),
            ("emailClaim", "Email claim", "email", DataType.String),
            ("roleClaim", "Role claim", "groups", DataType.String),
            ("requesterValues", "Requester binding", null, DataType.String),
            ("managerValues", "Manager binding", null, DataType.String),
            ("adminValues", "Admin binding", null, DataType.String),
            ("autoRegister", "Create accounts on first sign-in", "true", DataType.Boolean)
        };
        yield return new ExtensionSettingsGroupDefinition
        {
            ExtensionId = Constants.ExtensionId,
            Name = Constants.GroupName,
            SettingsSchema = [.. fields.Select(field => new SettingSchemaDefinition
            {
                Key = field.Key,
                DisplayName = field.Label,
                DefaultValue = field.Default,
                Type = field.Type,
                Secret = field.Key == "clientSecret",
                ProtectAtRest = field.Key == "clientSecret"
            })]
        };
    }
}
