using System.Collections.Generic;

using Magpie.Models;

namespace Magpie.Extensions.Emby;

internal sealed record EmbyLibrariesResult
{
    public IReadOnlyList<SettingSchemaOption> Options { get; init; } = [];

    public ConfigurationFailureKind FailureKind { get; init; }
}
