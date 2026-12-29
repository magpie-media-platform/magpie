using System;

namespace Magpie.Extensions.Newznab;

internal sealed class NewznabAuthenticationException(int code, string description) :
    Exception($"Newznab authentication failure ({code}): {description}")
{
    public int Code { get; } = code;

    public string Description { get; } = description;
}
