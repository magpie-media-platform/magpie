![Magpie](logo.png)

# LDAP extension for Magpie

[Magpie](https://github.com/magpie-media-platform/magpie) is a self-hosted media manager for any media type, including movies, TV shows, music, and books, with the ability to add more through extensions.

The LDAP extension adds directory sign-in to Magpie. It supports LDAPS, account creation at first sign-in, and a query binding for each Magpie role.

## Configuring the directory

With [Admin access](https://github.com/magpie-media-platform/magpie/blob/main/docs/reference/roles.md), open **Admin > LDAP**.

1. Enter the host and the LDAPS port. Magpie does not support unencrypted LDAP or StartTLS. An Active Directory domain controller offers LDAPS when it has a suitable server certificate. Use a hostname without a URL scheme. The server certificate must be valid for that hostname and trusted by the machine or container that runs Magpie. Install your directory CA in its system trust store when necessary. Magpie connects to the first address that the host name resolves to.
2. Enter a search account's bind DN and password. Give that account read access to the required directory entries and attributes.
3. Enter the user search base DN and an LDAP user filter. The filter selects accounts allowed to sign in. Enter every filter as one expression in parentheses, for example `(&(objectClass=person)(department=it))`.
4. Set the login attributes, canonical username attribute, stable identity attribute, and optional email attribute.
5. Select **Test connection**. This checks encryption, the search account bind, access to the base DN, whether the directory accepts the filters, and whether one account that the user filter selects, and that has a login attribute, also has the username and identity attributes. If the test names an entry that must not sign in, such as a contact, exclude it with the user filter. Re-enter a saved bind password to test it. Testing uses the values in the form. The [host logs](https://github.com/magpie-media-platform/magpie/blob/main/docs/administration/observability.md#reading-host-logs) hold the details of a failed test.
6. Configure role bindings, and repeat the test after you change them. Review **Create accounts on first sign-in**. This setting is on by default. An eligible user who matches no binding receives the Viewer role. Clear the setting to limit sign-in to accounts that already have an LDAP link.
7. Select **Enable LDAP sign-in**, then select **Save settings**.

Use HTTPS for the Magpie admin page. The page sends the bind password to Magpie for tests and saves. The server encrypts the password before it stores it. Settings responses omit the saved password. A blank password field preserves it. **Clear** removes it when you save.

## Accounts and attributes

**Login attributes** is a comma-separated list of attributes accepted in the login field. For example, `uid,mail` accepts a username or email address. Magpie uses **Username attribute** as the account name in either case. A login must resolve to exactly one directory entry.

Use an immutable directory attribute for **Stable identity attribute**. OpenLDAP commonly supplies `entryUUID`. Active Directory supplies the binary `objectGUID` attribute. Both text and binary identity values are supported. Directory usernames can change without creating another Magpie account. The existing Magpie account name is retained.

With **Create accounts on first sign-in** enabled, a successful directory login creates the account when necessary. If another account has the same username, Magpie refuses to create the account. If you disable account creation, only users with an existing LDAP link can sign in through LDAP. Magpie does not store the directory user's password. Disabled or locked Magpie accounts cannot sign in through LDAP. Failed LDAP sign-ins do not lock the Magpie account, so set a lockout policy in the directory. If Magpie is reachable from the internet, also limit requests to `/api/auth/login` at the reverse proxy.

## Role bindings

Each role has an LDAP filter. The highest matching role applies. Accounts allowed by the user filter receive Viewer access when no role binding matches. Magpie evaluates bindings on each sign-in and updates the account's role. Manual role changes can therefore be replaced at the next LDAP sign-in. Removing a user from the directory does not end an open Magpie session. Disable the Magpie account to end access at once. The existing last-administrator protection still applies. Keep a local administrator account available.

By default, each binding is evaluated on the authenticated user entry. For example, an AD Admin binding can use:

```ldap
(memberOf=CN=MagpieAdmins,OU=Groups,DC=example,DC=test)
```

AD nested group membership can use its extensible matching rule:

```ldap
(memberOf:1.2.840.113556.1.4.1941:=CN=MagpieAdmins,OU=Groups,DC=example,DC=test)
```

These filters are supplied to the directory as configured. AD resolves the matching rule. Ordinary `memberOf` searches do not include nested membership or primary-group membership automatically. Configure a filter appropriate for your directory.

To search group entries instead, set **Role search base DN** to their subtree. Each binding searches below that base. Each nonempty binding must use `{dn}` for the authenticated user's distinguished name or `{username}` for the resolved canonical username. For example:

```ldap
(&(objectClass=groupOfNames)(cn=magpie-managers)(member={dn}))
```

Values substituted into filters are escaped. Role query failures prevent sign-in. They do not grant a fallback role. Select a role search base DN that the configured directory holds and that the search account can read. The timeout applies to the complete LDAP login, including searches and credential verification. Magpie checks it between directory requests, so a request that is running can extend it.

## Active Directory example

Use your directory's actual base DNs and filters. A common attribute configuration is:

| Setting                   | Value                              |
| ------------------------- | ---------------------------------- |
| Login attributes          | `sAMAccountName,userPrincipalName` |
| Username attribute        | `sAMAccountName`                   |
| Stable identity attribute | `objectGUID`                       |
| Email attribute           | `mail`                             |

The extension supports LDAP directories generally. AD-specific group and account selection behavior is controlled by your filters.

---

[First-party extensions](https://github.com/magpie-media-platform/magpie/blob/main/docs/extensions.md) | [Documentation](https://github.com/magpie-media-platform/magpie/blob/main/docs/README.md)
