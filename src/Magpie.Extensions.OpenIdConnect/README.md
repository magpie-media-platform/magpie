![Magpie](logo.png)

# OpenID Connect extension for Magpie

[Magpie](https://github.com/magpie-media-platform/magpie) is a self-hosted media manager for any media type, including movies, TV shows, music, and books, with the ability to add more through extensions.

The OpenID Connect extension lets people sign in to Magpie through an identity provider, such as Authelia, that supports OpenID Connect. The login page shows a button for the provider. Local sign-in and [API keys](https://github.com/magpie-media-platform/magpie/blob/main/docs/administration/access.md#issuing-an-api-key) continue to operate.

## Registering Magpie with the provider

Register Magpie as a confidential client that uses the authorization code flow with PKCE and the `form_post` response mode. Use the redirect URI that the settings page shows. It is the Magpie address followed by `/api/oidc/callback`, for example `https://magpie.example.com/api/oidc/callback`. Let the client authenticate at the token endpoint with `client_secret_post`, and allow the scopes that you configure.

Magpie must use HTTPS, because the browser keeps the sign-in cookies only on a secure connection. A connection to `localhost` is an exception for tests. If a reverse proxy ends the TLS connection, list the proxy in [`Magpie:KnownProxies`](https://github.com/magpie-media-platform/magpie/blob/main/docs/administration/access.md#publishing-a-network-address) so that Magpie sees the original scheme. Configure the proxy to preserve the public `Host` header, including the port if it is nonstandard.

Publish the UI and the sign-in routes on the same origin. If you run the API on a separate host, proxy `/api` through the UI host and preserve the public host and scheme. For local development, Vite forwards the sign-in routes to the API. Register `http://localhost:5173/api/oidc/callback` when you use the default Vite address.

This is an example Authelia client:

```yaml
identity_providers:
  oidc:
    clients:
      - client_id: "magpie"
        client_name: "Magpie"
        client_secret: "$pbkdf2-sha512$..."
        authorization_policy: "one_factor"
        require_pkce: true
        pkce_challenge_method: "S256"
        redirect_uris:
          - "https://magpie.example.com/api/oidc/callback"
        scopes: ["openid", "profile", "email", "groups"]
        response_types: ["code"]
        response_modes: ["form_post"]
        grant_types: ["authorization_code"]
        token_endpoint_auth_method: "client_secret_post"
```

## Configuring sign-in

With [Admin access](https://github.com/magpie-media-platform/magpie/blob/main/docs/reference/roles.md), open **Admin > OpenID Connect**. The extension's page under **Admin > Extensions** shows the same editor. Enter the **Issuer URL**, the **Client ID**, and the **Client secret**, select **Enable OpenID Connect sign-in**, and save. The issuer URL must use HTTPS. Magpie reads the provider configuration from `/.well-known/openid-configuration` below it. Magpie stores the client secret encrypted and does not show it again.

The settings service encrypts the client secret for both the general settings API and `PATCH /api/oidc/settings`. If an earlier installation stored the secret as plain text, save it again on this page to enable sign-in.

Magpie reads the user's claims from the ID token and from the userinfo endpoint. Set **Username claim**, **Email claim**, and **Role claim** to the claim names that your provider sends. The defaults are `preferred_username`, `email`, and `groups`. Every sign-in needs the username claim, but its value names the account only when Magpie creates it. Leave **Email claim** empty to store no email address for new accounts.

## Assigning roles

The Requester, Manager, and Admin bindings are comma-separated lists of values of the role claim, for example group names. The values must match exactly, including letter case. A value cannot contain a comma, so configure the provider to send group names and not distinguished names. At each sign-in, Magpie gives the user the highest [role](https://github.com/magpie-media-platform/magpie/blob/main/docs/reference/roles.md) whose binding matches. A user that matches no binding gets the Viewer role and can sign in.

To limit who can sign in, limit access at the provider, for example with an Authelia authorization policy for the Magpie client.

When the bindings give a user a different role, the next sign-in changes the role and ends the user's other Magpie sessions. Magpie does not change the role of the last enabled administrator to a lower role. If a sign-in would do this, Magpie refuses the sign-in.

## Accounts

The first sign-in creates a Magpie account when **Create accounts on first sign-in** is selected. Magpie links the account to the issuer and the subject (`sub`) of the provider identity, not to the username or the email address. If the username belongs to a different Magpie account during first registration, Magpie refuses to create the account. For a linked account, Magpie checks the issuer and subject even if the provider username changes. Clear the setting to let only accounts that this provider created before sign in.

A disabled or locked account cannot sign in. Signing out of Magpie ends the Magpie session only. It does not sign the user out of the provider. Removing a user at the provider does not end an open Magpie session. Disable the Magpie account to end access at once.

## Checking a failed sign-in

When a sign-in fails, the login page shows an error. The [host logs](https://github.com/magpie-media-platform/magpie/blob/main/docs/administration/observability.md#reading-host-logs) can identify a missing username claim or a refused role change. If the log says `Unable to obtain configuration from`, the issuer URL is wrong or the host cannot reach the provider. Saving the settings does not check this. If the log says `Correlation failed`, the browser did not return the sign-in cookies. Open Magpie over HTTPS, and list a reverse proxy in `Magpie:KnownProxies`. If the log reports no usable linked account or a username conflict, check the account link, the account status and whether another account has the same username. A settings change can interrupt a sign-in. Check that the provider is still enabled and configured, then sign in again.

---

[First-party extensions](https://github.com/magpie-media-platform/magpie/blob/main/docs/extensions.md) | [Documentation](https://github.com/magpie-media-platform/magpie/blob/main/docs/README.md)
