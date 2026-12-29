using System.Collections.Generic;
using System.Net.Http;

using Magpie.Models;
using Magpie.Models.Enums;
using Magpie.Sdk.Services;
using Magpie.Torrents;

namespace Magpie.Extensions.Deluge;

internal sealed class DelugeDownloadClientIntegration(
    DelugeClient client,
    IHttpClientFactory httpClientFactory,
    IIndexerService indexerService) :
    TorrentDownloadClientIntegration<DelugeSettings>(
        client,
        httpClientFactory,
        indexerService,
        TorrentFileHttpClientName)
{
    public const string TorrentFileHttpClientName = "magpie.deluge.torrentfile";

    public override string ProviderType => Constants.ProviderTypeId;

    public override string DisplayName => Constants.DisplayName;

    public override IReadOnlyList<SettingSchemaDefinition> SettingsSchema { get; } =
    [
        new()
        {
            Key = DelugeSettings.HostKey,
            Type = DataType.String,
            DisplayName = "Host",
            Description = "Base URL of the Deluge Web UI. Configure exactly one daemon in the Web UI.",
            Required = true,
            Placeholder = "http://localhost:8112",
        },
        new()
        {
            Key = DelugeSettings.PasswordKey,
            Type = DataType.String,
            DisplayName = "Password",
            Secret = true,
            Required = true,
            Description = "The web password for the Deluge Web UI.",
        },
        new()
        {
            Key = DelugeSettings.DownloadDirectoryKey,
            Type = DataType.String,
            DisplayName = "Download directory",
            Description =
                "Optional. Directory to store downloaded files. When omitted, Deluge uses its default.",
        },
        new()
        {
            Key = DelugeSettings.LabelKey,
            Type = DataType.String,
            DisplayName = "Label",
            DefaultValue = DelugeSettings.DefaultLabel,
            Description = "The Deluge Label plugin applies this label. Use letters, numbers, hyphens or underscores.",
        },
        new()
        {
            Key = DelugeSettings.PausedKey,
            Type = DataType.Boolean,
            DisplayName = "Add as paused",
            DefaultValue = "false",
            Description = "When true, torrents are added to Deluge in a paused state.",
        },
        new()
        {
            Key = DownloadClientSettingsKeys.HonorClientHoldPolicy,
            Type = DataType.Boolean,
            DisplayName = "Honor client hold policy",
            DefaultValue = "true",
            Description =
                "When true, cleanup waits until Deluge finishes seeding according to its ratio limit.",
        },
    ];

    protected override DelugeSettings ParseSettings(IReadOnlyDictionary<string, string> settings)
    {
        return DelugeSettings.Parse(settings);
    }
}
