using System;

namespace Magpie.Extensions.Torznab;

internal sealed class TorznabException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}
