(() => {
  const context = document.currentScript?.magpieExtensionContext;
  if (!context?.fetch || !context.loadAssetText || !context.waitUntil) {
    throw new Error("LDAP extension context is unavailable");
  }
  context.waitUntil(initialize());

  async function initialize() {
    const template = new DOMParser()
      .parseFromString(
        await context.loadAssetText("metadata-settings.html"),
        "text/html",
      )
      .querySelector("template");
    if (!template || customElements.get("magpie-ldap-settings")) return;

    class LdapSettings extends HTMLElement {
      static get observedAttributes() {
        return [
          "data-magpie-role",
          "data-magpie-api-base",
          "data-magpie-extension-id",
        ];
      }

      constructor() {
        super();
        this.attachShadow({ mode: "open" });
        this.shadowRoot.append(template.content.cloneNode(true));
        const style = document.createElement("style");
        style.textContent = `
          fieldset { min-width:0; margin:0; padding:0; border:0; display:flex;
            flex-direction:column; gap:var(--space-md,16px); }
          legend { font-weight:600; padding:var(--space-md,16px) 0; }
          input[type=checkbox] { flex:none; width:24px; height:24px; min-height:0; padding:0; margin:8px; }
          .actions { flex-wrap:wrap; }
          [data-status] { flex:1 1 100%; }
          .field-help { overflow-wrap:anywhere; }
        `;
        this.shadowRoot.append(style);
        this.shadowRoot.querySelector("[data-title]").textContent =
          "LDAP authentication";
        this.shadowRoot.querySelector("[data-description]").textContent =
          "Choose who can sign in and bind LDAP queries to Magpie roles. The highest matching role applies on each sign-in.";
        this.shadowRoot.querySelector("button[type=submit]").textContent =
          "Save settings";
        const test = document.createElement("button");
        test.type = "button";
        test.textContent = "Test connection";
        test.addEventListener("click", () => this.test());
        this.shadowRoot.querySelector(".actions").prepend(test);
        this.shadowRoot
          .querySelector("form")
          .addEventListener("submit", (event) => {
            event.preventDefault();
            this.save();
          });
        this.values = {};
        this.original = {};
        this.schema = [];
        this.loaded = false;
        this.busy = false;
        this.clearSecret = false;
      }

      connectedCallback() {
        this.load();
      }

      disconnectedCallback() {
        this.abort?.abort();
      }

      attributeChangedCallback(name, before, after) {
        if (!this.isConnected || before === after) return;
        if (name === "data-magpie-role") this.updateControls();
        else this.load();
      }

      get path() {
        return `/settings/groups/${encodeURIComponent(this.getAttribute("data-magpie-extension-id") || "")}/magpie.ldap`;
      }

      get canEdit() {
        return this.getAttribute("data-magpie-role")?.toLowerCase() === "admin";
      }

      request(path, options = {}) {
        return context.fetch(path, {
          ...options,
          baseUrl:
            this.getAttribute("data-magpie-api-base") || context.apiBaseUrl,
          signal: this.abort?.signal,
        });
      }

      message(text, kind = "info") {
        const status = this.shadowRoot.querySelector("[data-status]");
        status.textContent = text;
        status.dataset.kind = kind;
      }

      reportChanges() {
        const dirty =
          this.loaded &&
          (this.clearSecret ||
            Object.keys(this.values).some(
              (key) => this.values[key] !== this.original[key],
            ));
        this.dispatchEvent(
          new CustomEvent("magpie-unsaved-changes", {
            bubbles: true,
            composed: true,
            detail: { dirty },
          }),
        );
      }

      updateControls() {
        for (const input of this.shadowRoot.querySelectorAll("input,button")) {
          input.disabled = this.busy || !this.loaded || !this.canEdit;
        }
      }

      async load() {
        this.abort?.abort();
        const abort = new AbortController();
        this.abort = abort;
        this.loaded = false;
        this.updateControls();
        this.message("Loading settings…");
        try {
          const data = await (await this.request(this.path)).json();
          if (abort.signal.aborted || !this.isConnected) return;
          if (!data.schemaResolved)
            throw new Error("The LDAP settings schema is unavailable.");
          this.schema = data.schema;
          const stored = Object.fromEntries(
            (data.settings || []).map((setting) => [
              setting.key,
              setting.value,
            ]),
          );
          this.storedKeys = new Set(Object.keys(stored));
          this.secretSet = data.secretSettings?.bindPassword?.isSet === true;
          if (this.secretSet) this.storedKeys.add("bindPassword");
          this.values = Object.fromEntries(
            this.schema.map((field) => [
              field.key,
              field.secret
                ? ""
                : (stored[field.key] ?? field.defaultValue ?? ""),
            ]),
          );
          this.original = { ...this.values };
          this.clearSecret = false;
          this.loaded = true;
          this.renderFields();
          this.reportChanges();
          this.message("");
        } catch (error) {
          if (!abort.signal.aborted)
            this.message(
              error.message || "Failed to load LDAP settings.",
              "error",
            );
        } finally {
          if (!abort.signal.aborted) this.updateControls();
        }
      }

      renderFields() {
        const fields = this.shadowRoot.querySelector("[data-fields]");
        fields.replaceChildren();
        const sections = [
          [
            "Connection",
            [
              "enabled",
              "host",
              "port",
              "timeoutSeconds",
              "bindDn",
              "bindPassword",
            ],
          ],
          [
            "Users",
            [
              "baseDn",
              "userFilter",
              "loginAttributes",
              "usernameAttribute",
              "idAttribute",
              "emailAttribute",
              "autoRegister",
            ],
          ],
          [
            "Role bindings",
            [
              "roleBaseDn",
              "viewerFilter",
              "requesterFilter",
              "managerFilter",
              "adminFilter",
            ],
          ],
        ];
        for (const [title, keys] of sections) {
          const section = document.createElement("fieldset");
          const legend = document.createElement("legend");
          legend.textContent = title;
          section.append(legend);
          for (const key of keys) {
            const field = this.schema.find((item) => item.key === key);
            if (!field) continue;
            const row = document.createElement("div");
            row.className = "field";
            const label = document.createElement("label");
            label.htmlFor = `ldap-${key}`;
            label.textContent = field.displayName;
            row.append(label);
            const box = document.createElement("div");
            box.className = "field-input";
            const input = document.createElement("input");
            input.id = label.htmlFor;
            input.name = key;
            input.type = field.secret
              ? "password"
              : field.type === "Boolean"
                ? "checkbox"
                : "text";
            input.autocomplete = "off";
            input.value = this.values[key];
            if (input.type === "checkbox")
              input.checked = /^(1|true)$/i.test(this.values[key].trim());
            if (field.secret && this.secretSet)
              input.placeholder = "Saved password";
            input.addEventListener("input", () => {
              this.values[key] =
                input.type === "checkbox" ? String(input.checked) : input.value;
              this.reportChanges();
            });
            box.append(input);
            if (field.secret && this.secretSet) {
              const clear = document.createElement("button");
              clear.type = "button";
              clear.textContent = "Clear";
              clear.setAttribute("aria-label", "Clear saved bind password");
              clear.addEventListener("click", () => {
                this.clearSecret = true;
                this.values[key] = "";
                input.value = "";
                input.placeholder = "Enter bind password";
                clear.disabled = true;
                this.reportChanges();
              });
              box.append(clear);
            }
            row.append(box);
            const help = document.createElement("span");
            help.id = `${input.id}-help`;
            help.className = "field-help";
            help.textContent = field.description || "";
            input.setAttribute("aria-describedby", help.id);
            row.append(help);
            section.append(row);
          }
          fields.append(section);
        }
      }

      async save() {
        if (!this.loaded || this.busy || !this.canEdit) return;
        this.busy = true;
        this.updateControls();
        const settings = { add: {}, update: {}, remove: [] };
        for (const field of this.schema) {
          const value = this.values[field.key];
          if (!field.secret && value === this.original[field.key]) continue;
          if (field.secret && !value) {
            if (this.clearSecret && this.secretSet)
              settings.remove.push(field.key);
            continue;
          }
          const target = this.storedKeys.has(field.key)
            ? settings.update
            : settings.add;
          target[field.key] = value;
        }
        try {
          const { problem } = await (
            await this.request("/ldap/settings", {
              method: "PATCH",
              body: { settings },
            })
          ).json();
          await this.load();
          if (this.loaded)
            this.message(
              problem ? `Settings saved. ${problem}` : "Settings saved.",
              problem ? "error" : "success",
            );
        } catch (error) {
          if (!this.abort.signal.aborted)
            this.message(error.message || "Failed to save settings.", "error");
        } finally {
          this.busy = false;
          this.updateControls();
        }
      }

      async test() {
        if (!this.loaded || this.busy || !this.canEdit) return;
        if (!this.values.bindPassword) {
          this.message(
            "Re-enter the bind password to test this connection.",
            "error",
          );
          return;
        }
        this.busy = true;
        this.updateControls();
        this.message("Testing connection…");
        try {
          const result = await (
            await this.request(`${this.path}/test`, {
              method: "POST",
              body: { settings: { ...this.values } },
            })
          ).json();
          if (!this.abort.signal.aborted)
            this.message(result.message, result.success ? "success" : "error");
        } catch (error) {
          if (!this.abort.signal.aborted)
            this.message(error.message || "LDAP test failed.", "error");
        } finally {
          this.busy = false;
          this.updateControls();
        }
      }
    }
    customElements.define("magpie-ldap-settings", LdapSettings);
  }
})();
