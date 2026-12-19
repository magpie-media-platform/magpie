using System;

namespace Magpie.Extensions.Plex;

internal sealed class PlexAuthenticationException(string message) : Exception(message);
