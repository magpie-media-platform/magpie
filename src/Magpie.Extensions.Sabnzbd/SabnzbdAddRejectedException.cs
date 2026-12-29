using System;

namespace Magpie.Extensions.Sabnzbd;

internal sealed class SabnzbdAddRejectedException(string message, bool transient = false) : Exception(message)
{
    internal bool Transient { get; } = transient;
}
