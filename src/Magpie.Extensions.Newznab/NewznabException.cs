using System;

namespace Magpie.Extensions.Newznab;

internal sealed class NewznabException(int code, string description) :
    Exception($"Newznab error {code}: {description}")
{
    public int Code { get; } = code;

    public string Description { get; } = description;
}
