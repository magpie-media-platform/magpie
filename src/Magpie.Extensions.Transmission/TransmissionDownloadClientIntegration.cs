using System.Collections.Generic;
using System.Net.Http;

using Magpie.Models;
using Magpie.Models.Enums;
using Magpie.Sdk.Services;
using Magpie.Torrents;

namespace Magpie.Extensions.Transmission;

internal sealed class TransmissionDownloadClientIntegration(
    TransmissionClient client,
    IHttpClientFactory httpClientFactory,
    IIndexerService indexerService) :
    TorrentDownloadClientIntegration<TransmissionSettings>(
        client,
        httpClientFactory,
        indexerService,
        TorrentFileHttpClientName)
{
    public const string TorrentFileHttpClientName = "magpie.transmission.torrentfile";

    public override string ProviderType => Constants.ProviderTypeId;

    public override string DisplayName => Constants.DisplayName;

    public override IReadOnlyList<SettingSchemaDefinition> SettingsSchema { get; } =
    [
        new()
        {
            Key = TransmissionSettings.HostKey,
            Type = DataType.String,
            DisplayName = "Host",
            Description = "Base URL of Transmission (e.g. http://localhost:9091).",
            Required = true,
            Placeholder = "http://localhost:9091",
        },
        new()
        {
            Key = TransmissionSettings.UsernameKey,
            Type = DataType.String,
            DisplayName = "Username",
            Description = "Optional. Required when Transmission enforces authentication.",
        },
        new()
        {
            Key = TransmissionSettings.PasswordKey,
            Type = DataType.String,
            DisplayName = "Password",
            Secret = true,
            Description = "Optional. Required when Transmission enforces authentication.",
        },
        new()
        {
            Key = TransmissionSettings.DownloadDirectoryKey,
            Type = DataType.String,
            DisplayName = "Download directory",
            Description =
                "Optional. Directory to store downloaded files. When omitted, Transmission uses its default.",
        },
        new()
        {
            Key = TransmissionSettings.PausedKey,
            Type = DataType.Boolean,
            DisplayName = "Add as paused",
            DefaultValue = "false",
            Description = "When true, torrents are added to Transmission in a paused state.",
        },
        new()
        {
            Key = DownloadClientSettingsKeys.HonorClientHoldPolicy,
            Type = DataType.Boolean,
            DisplayName = "Honor client hold policy",
            DefaultValue = "true",
            Description =
                "When true, cleanup waits until Transmission finishes seeding according to its ratio or idle limits.",
        },
    ];

    protected override TransmissionSettings ParseSettings(IReadOnlyDictionary<string, string> settings)
    {
        return TransmissionSettings.Parse(settings);
    }
}
