namespace Magpie.Extensions.Newznab;

internal sealed record NewznabPreset(
    string ProviderType,
    string DisplayName,
    string DefaultBaseUrl,
    string DefaultApiPath = "/api");
