using Magpie.Models.Enums;

namespace Magpie.Torrents;

internal readonly record struct MappingResult(DownloadStatus Status, string? StatusReason, bool HeldByPolicy = false);
