(() => {
  const extensionContext = document.currentScript?.magpieExtensionContext;
  if (!extensionContext?.fetch) {
    throw new Error("Plex extension context is unavailable");
  }
  const hostKey = "host";
  const tokenKey = "token";

  function connectionSettings(context) {
    const state = context.state;
    const settings = {};
    if (typeof state[hostKey] === "string" && state[hostKey].trim()) {
      settings[hostKey] = state[hostKey];
    }
    if (typeof state[tokenKey] === "string" && state[tokenKey].trim()) {
      settings[tokenKey] = state[tokenKey];
    }
    return settings;
  }

  function discoveryError(message, notConfigured) {
    const error = new Error("Plex library discovery failed.");
    error.userMessage = message;
    if (notConfigured) {
      error.notConfigured = true;
    }
    return error;
  }

  async function fetchLibraries(serverId, settings) {
    let response;
    try {
      response = await extensionContext.fetch("/plex/libraries", {
        method: "POST",
        body: { mediaServerId: serverId, settings },
      });
    } catch (error) {
      if (error.status === 400) {
        throw discoveryError(
          "Check the host URL and re-enter the credentials after a host change.",
        );
      }
      if (error.status === 422) {
        const credentialError = discoveryError(
          "Plex rejected the token. Check the credentials and retry.",
        );
        credentialError.name = "PlexAuthenticationError";
        throw credentialError;
      }
      if (error.status === 401 || error.status === 403) {
        throw error;
      }
      throw discoveryError(
        "Failed to connect to Plex. Check the host and network, then retry.",
      );
    }
    const data = await response.json();
    return Array.isArray(data) ? data : [];
  }

  function listLibraries(context) {
    const settings = connectionSettings(context);
    const serverId = context.entityId || null;
    if (!settings[hostKey] || (!serverId && !settings[tokenKey])) {
      throw discoveryError(
        "Enter the Plex host URL and token to load libraries.",
        true,
      );
    }
    return fetchLibraries(serverId, settings);
  }

  const namespaceRoot = (window.magpiePlex = window.magpiePlex || {});
  namespaceRoot.listLibraries = listLibraries;
})();
