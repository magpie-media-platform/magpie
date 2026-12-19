using System;

namespace Magpie.Extensions.Emby;

internal sealed class EmbyAuthenticationException(string message) : Exception(message);
