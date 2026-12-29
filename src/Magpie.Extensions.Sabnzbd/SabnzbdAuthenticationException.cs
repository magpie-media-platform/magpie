using System;

namespace Magpie.Extensions.Sabnzbd;

internal sealed class SabnzbdAuthenticationException(string message) : Exception(message);
