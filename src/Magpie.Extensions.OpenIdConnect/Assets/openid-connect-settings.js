(() => {
  const tagName = "magpie-openid-connect-settings";
  const groupName = "magpie.openid-connect";
  const extensionContext = document.currentScript?.magpieExtensionContext;
  if (
    !extensionContext?.loadAssetText ||
    !extensionContext.waitUntil ||
    !extensionContext.fetch
  ) {
    throw new Error("OpenID Connect settings extension context is unavailable");
  }
  if (customElements.get(tagName)) {
    return;
  }

  const fields = [
    {
      key: "enabled",
      label: "Enable OpenID Connect sign-in",
      type: "checkbox",
      default: "false",
      help: "Shows the sign-in button on the login page. Local sign-in and API keys stay available.",
    },
    {
      key: "displayName",
      label: "Button label",
      default: "OpenID Connect",
      help: "The text on the login page button, such as the name of your identity provider.",
    },
    {
      key: "authority",
      label: "Issuer URL",
      placeholder: "https://auth.example.com",
      help: "The HTTPS issuer URL. Magpie reads the provider configuration from /.well-known/openid-configuration.",
    },
    {
      key: "clientId",
      label: "Client ID",
      help: "The client ID that the provider issued for Magpie.",
    },
    {
      key: "clientSecret",
      label: "Client secret",
      type: "password",
      help: "Magpie encrypts the client secret before saving it. Leave empty to keep the saved secret.",
    },
    {
      key: "scopes",
      label: "Scopes",
      default: "openid profile email groups",
      help: "Space-separated scopes. Magpie always requests openid.",
    },
    {
      key: "usernameClaim",
      label: "Username claim",
      default: "preferred_username",
      help: "Required at every sign-in. Its value names the account only when Magpie creates it.",
    },
    {
      key: "emailClaim",
      label: "Email claim",
      default: "email",
      allowEmpty: true,
      help: "Leave empty to store no email address.",
    },
    {
      key: "roleClaim",
      label: "Role claim",
      default: "groups",
      help: "The claim whose values the role bindings compare. Values must match exactly.",
    },
    {
      key: "requesterValues",
      label: "Requester binding",
      help: "Comma-separated claim values for Requester.",
    },
    {
      key: "managerValues",
      label: "Manager binding",
      help: "Comma-separated claim values for Manager.",
    },
    {
      key: "adminValues",
      label: "Admin binding",
      help: "Comma-separated claim values for Admin. At each sign-in the highest matching role applies, and a user that matches no binding gets Viewer.",
    },
    {
      key: "autoRegister",
      label: "Create accounts on first sign-in",
      type: "checkbox",
      default: "true",
      help: "Without this, only accounts that this provider created before can sign in. Magpie never links a provider identity to an existing local account.",
    },
  ];

  const unusableMessage =
    "Sign-in is not available with the saved settings. Check that the issuer URL uses HTTPS and that the client ID is set, then enter the client secret again on this page.";

  const insecureMessage =
    "Sign-in does not work at this address, because browsers keep the sign-in cookies only over HTTPS. Open Magpie over HTTPS.";

  function fieldValue(field, values) {
    const value = String(values[field.key] ?? "");
    return field.type === "password" ? value : value.trim();
  }

  function booleanValue(value) {
    const text = String(value ?? "")
      .trim()
      .toLowerCase();
    return text === "1" || text === "true";
  }

  extensionContext.waitUntil(
    extensionContext.loadAssetText("metadata-settings.html").then((html) => {
      const template = new DOMParser()
        .parseFromString(html, "text/html")
        .querySelector("template#metadata-settings-template");
      if (!template) {
        throw new Error("OpenID Connect settings template is invalid");
      }
      customElements.define(tagName, createElement(template));
    }),
  );

  function createElement(template) {
    return class OpenIdConnectSettingsElement extends HTMLElement {
      constructor() {
        super();
        this.attachShadow({ mode: "open" });
        this.saved = {};
        this.values = {};
        this.secretSet = false;
        this.status = "";
        this.kind = "";
        this.busy = false;
        this.problem = null;
        this.loaded = false;
        this.baseline = {};
        this.reportedDirty = false;
      }

      connectedCallback() {
        this.load();
      }

      disconnectedCallback() {
        if (this.reportedDirty) {
          this.reportedDirty = false;
          this.dispatchUnsavedChanges(false);
        }
      }

      baseUrl() {
        return (
          this.getAttribute("data-magpie-api-base") ||
          extensionContext.apiBaseUrl
        ).replace(/\/+$/, "");
      }

      request(path, options) {
        return extensionContext.fetch(path, {
          ...options,
          baseUrl: this.baseUrl(),
        });
      }

      async load() {
        this.busy = true;
        this.render();
        try {
          const extensionId =
            this.getAttribute("data-magpie-extension-id") || "";
          const response = await this.request(
            `/settings/groups/${encodeURIComponent(extensionId)}/${encodeURIComponent(groupName)}`,
            { method: "GET" },
          ).catch((error) => {
            if (error.status === 404) {
              return null;
            }
            throw error;
          });
          const group = response ? await response.json() : {};
          this.saved = Object.fromEntries(
            (group.settings || []).map((setting) => [
              setting.key,
              setting.value,
            ]),
          );
          this.secretSet = Boolean(group.secretSettings?.clientSecret?.isSet);
          this.values = Object.fromEntries(
            fields.map((field) => [
              field.key,
              field.type === "password"
                ? ""
                : (this.saved[field.key] ?? field.default ?? ""),
            ]),
          );
          this.baseline = { ...this.values };
          this.loaded = true;
        } catch (error) {
          // Without the stored settings there is no baseline, so the form stays read-only until a load succeeds.
          this.setStatus(
            error instanceof Error ? error.message : "Failed to load settings",
            "error",
          );
          this.busy = false;
          this.render();
          return false;
        }

        this.problem = null;
        if (booleanValue(this.saved.enabled)) {
          try {
            const signIns = await (
              await this.request("/auth/sign-ins", { method: "GET" })
            ).json();
            const usable = signIns.some(
              (signIn) => signIn.path === "/api/oidc/login",
            );
            this.problem = !usable
              ? unusableMessage
              : window.isSecureContext
                ? null
                : insecureMessage;
          } catch (error) {
            this.problem =
              `Sign-in availability could not be checked. ${error instanceof Error ? error.message : ""}`.trim();
          }
        }
        this.setStatus(this.problem ?? "", this.problem ? "error" : "");
        this.busy = false;
        this.render();
        return true;
      }

      changed() {
        return this.loaded && Object.keys(this.patch().settings).length > 0;
      }

      patch() {
        const settings = { add: {}, update: {}, remove: [] };
        for (const field of fields) {
          const value = fieldValue(field, this.values);
          const exists =
            field.type === "password"
              ? this.secretSet
              : field.key in this.saved;
          const baseline = fieldValue(field, this.baseline);
          if (
            field.type === "checkbox"
              ? booleanValue(value) === booleanValue(baseline)
              : value === baseline
          ) {
            continue;
          }
          if (!value && !field.allowEmpty) {
            if (exists) {
              settings.remove.push(field.key);
            }
          } else if (!exists) {
            settings.add[field.key] = value;
          } else {
            settings.update[field.key] = value;
          }
        }
        for (const [key, part] of Object.entries(settings)) {
          if (Object.keys(part).length === 0) {
            delete settings[key];
          }
        }
        return { settings };
      }

      async save(event) {
        event.preventDefault();
        if (this.busy) {
          return;
        }
        if (!this.loaded) {
          await this.load();
          return;
        }
        const body = this.patch();
        if (Object.keys(body.settings).length === 0) {
          this.setStatus("No changes to save.", "success");
          this.render();
          return;
        }
        this.busy = true;
        this.render();
        try {
          await this.request("/oidc/settings", { method: "PATCH", body });
          this.values.clientSecret = "";
          this.loaded = false;
          if (await this.load()) {
            this.setStatus(
              this.problem
                ? `Settings saved. ${this.problem}`
                : "Settings saved.",
              this.problem ? "error" : "success",
            );
          }
        } catch (error) {
          this.setStatus(
            error instanceof Error ? error.message : "Failed to save settings",
            "error",
          );
        } finally {
          this.busy = false;
          this.render();
        }
      }

      reportUnsavedChanges() {
        // A save in progress keeps the last report, so navigation stays guarded until the save completes.
        if (this.busy) {
          return;
        }
        const dirty = this.changed();
        if (dirty !== this.reportedDirty) {
          this.reportedDirty = dirty;
          this.dispatchUnsavedChanges(dirty);
        }
      }

      dispatchUnsavedChanges(dirty) {
        this.dispatchEvent(
          new CustomEvent("magpie-unsaved-changes", {
            bubbles: true,
            composed: true,
            detail: { dirty },
          }),
        );
      }

      setStatus(status, kind) {
        this.status = status;
        this.kind = kind;
      }

      render() {
        if (!this.shadowRoot.querySelector(".panel")) {
          this.shadowRoot.replaceChildren(template.content.cloneNode(true));
          const style = document.createElement("style");
          style.textContent =
            ".field-check{display:flex;align-items:center;gap:var(--space-xs,8px)}" +
            ".field-check input{width:16px;height:16px;margin:0}" +
            ".callback{overflow-wrap:anywhere;font-family:var(--font-mono,monospace)}";
          this.shadowRoot.append(style);
          this.shadowRoot
            .querySelector("form")
            .addEventListener("submit", (event) => this.save(event));
        }
        this.shadowRoot.querySelector("[data-title]").textContent =
          "OpenID Connect";
        const callbackUrl = new URL(
          `${this.baseUrl()}/oidc/callback`,
          window.location.href,
        ).href;
        const description = this.shadowRoot.querySelector("[data-description]");
        description.replaceChildren(
          "Register Magpie with your provider as a confidential client that uses the authorization code flow with PKCE. Use this redirect URI: ",
          Object.assign(document.createElement("span"), {
            className: "callback",
            textContent: callbackUrl,
          }),
        );

        const container = this.shadowRoot.querySelector("[data-fields]");
        container.replaceChildren(
          ...fields.map((field) => this.renderField(field)),
        );
        const status = this.shadowRoot.querySelector("[data-status]");
        status.textContent = this.busy ? "Working..." : this.status;
        status.dataset.kind = this.busy ? "info" : this.kind;
        const button = this.shadowRoot.querySelector('button[type="submit"]');
        button.textContent =
          this.loaded || this.busy ? "Save Settings" : "Retry";
        button.disabled = this.busy;
        this.reportUnsavedChanges();
      }

      renderField(field) {
        const id = `${tagName}-${field.key}`;
        const wrapper = Object.assign(document.createElement("div"), {
          className: "field",
        });
        const label = Object.assign(document.createElement("label"), {
          className: "field-label",
          htmlFor: id,
          textContent: field.label,
        });
        const input = Object.assign(document.createElement("input"), {
          id,
          name: field.key,
          type: field.type || "text",
          disabled: this.busy || !this.loaded,
          autocomplete: "off",
        });
        if (field.type === "checkbox") {
          input.checked = booleanValue(this.values[field.key]);
          input.addEventListener("change", () => {
            this.values[field.key] = input.checked ? "true" : "false";
            this.reportUnsavedChanges();
          });
          const row = Object.assign(document.createElement("div"), {
            className: "field-check",
          });
          row.append(input, label);
          wrapper.append(row);
        } else {
          input.value = this.values[field.key] ?? "";
          input.placeholder =
            field.type === "password" && this.secretSet
              ? "********"
              : field.placeholder || "";
          input.addEventListener("input", () => {
            this.values[field.key] = input.value;
            this.reportUnsavedChanges();
          });
          const box = Object.assign(document.createElement("div"), {
            className: "field-input",
          });
          box.append(input);
          wrapper.append(label, box);
        }
        wrapper.append(
          Object.assign(document.createElement("span"), {
            className: "field-help",
            textContent: field.help,
          }),
        );
        return wrapper;
      }
    };
  }
})();
