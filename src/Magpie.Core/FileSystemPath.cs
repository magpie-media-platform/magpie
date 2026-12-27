using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Magpie.Core;

internal static class FileSystemPath
{
    internal const int MaxSegmentLength = 255;

    internal static bool FitsSegment(string segment) =>
        segment.Length <= MaxSegmentLength && Encoding.UTF8.GetByteCount(segment) <= MaxSegmentLength;

    internal static string ToExtendedWindowsPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith("\\\\?\\", StringComparison.Ordinal) ||
            fullPath.StartsWith("\\\\.\\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.StartsWith("\\\\", StringComparison.Ordinal)
            ? "\\\\?\\UNC\\" + fullPath[2..]
            : "\\\\?\\" + fullPath;
    }

    internal static string LimitSegment(
        string segment, bool preserveExtension, int maxLength = MaxSegmentLength)
    {
        if (segment.Length <= maxLength && Encoding.UTF8.GetByteCount(segment) <= maxLength)
        {
            return segment;
        }

        var extension = preserveExtension ? Path.GetExtension(segment) : string.Empty;
        var suffix = "-" + Digest(segment)[..16] + extension;
        var budget = maxLength - Encoding.UTF8.GetByteCount(suffix);
        if (budget < 1)
        {
            throw new PathTooLongException("The file extension exceeds the filesystem component limit.");
        }

        var stem = preserveExtension ? segment[..^extension.Length] : segment;
        var result = new StringBuilder();
        foreach (var rune in stem.EnumerateRunes())
        {
            if (rune.Utf8SequenceLength > budget)
            {
                break;
            }

            result.Append(rune.ToString());
            budget -= rune.Utf8SequenceLength;
        }

        return result.ToString().TrimEnd(' ', '.') + suffix;
    }

    internal static string ReplacementBackupPath(string target, string lineage)
    {
        var backup = target + ".magpie-replace-" + lineage + ".orig";
        return FitsSegment(Path.GetFileName(backup))
            ? backup
            : Path.Combine(
                Path.GetDirectoryName(target)!, ".magpie-replace-" + Digest(target + "\0" + lineage) + ".orig");
    }

    internal static string ReserveSidecarSuffixes(string destination, IEnumerable<string> suffixes)
    {
        var extensionSize = Encoding.UTF8.GetByteCount(Path.GetExtension(destination));
        var suffixSize = suffixes.Select(Encoding.UTF8.GetByteCount).DefaultIfEmpty(extensionSize).Max();
        var name = LimitSegment(
            Path.GetFileName(destination),
            preserveExtension: true,
            maxLength: MaxSegmentLength - Math.Max(0, suffixSize - extensionSize));
        return Path.Combine(Path.GetDirectoryName(destination)!, name);
    }

    internal static void ValidateComponents(string path)
    {
        var relative = path[Path.GetPathRoot(path)!.Length..];
        foreach (var segment in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]))
        {
            if (!FitsSegment(segment))
            {
                throw new PathTooLongException("An import path component exceeds the filesystem limit: " + path);
            }
        }
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
