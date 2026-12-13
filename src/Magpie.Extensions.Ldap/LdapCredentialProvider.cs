using System;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Sdk.Auth;
using Magpie.Sdk.Security;
using Magpie.Sdk.Services;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.Ldap;

internal sealed class LdapCredentialProvider(
    ILdapDirectory directory,
    ISettingsService settingsService,
    IUserService users,
    IDataProtectionProvider protector,
    TimeProvider timeProvider,
    ILogger<LdapCredentialProvider> logger) : ICredentialAuthenticationProvider
{
    public string ProviderType => LdapExtension.ProviderType;

    public Task<AuthenticationAttempt> TryAuthenticateAsync(
        HttpContext context,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(AuthenticationAttempt.None);
    }

    public Task ChallengeAsync(HttpContext context, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public async Task<User?> VerifyCredentialsAsync(
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            return null;
        }

        try
        {
            var settings = await LdapSettings.LoadEnabledAsync(settingsService, protector, cancellationToken)
                .ConfigureAwait(false);
            if (settings is null)
            {
                return null;
            }

            var identity = await directory.AuthenticateAsync(settings, username, password, cancellationToken)
                .ConfigureAwait(false);
            if (identity is null)
            {
                return null;
            }

            User? user;
            if (settings.AutoRegister)
            {
                user = await users.CreateExternalAsync(
                    new ExternalUserCreate
                    {
                        ExtensionId = LdapExtension.ExtensionId,
                        ProviderType = ProviderType,
                        ExternalId = identity.ExternalId,
                        Username = identity.Username,
                        Email = identity.Email,
                        Role = identity.Role
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                user = await users.FindExternalAsync(
                    LdapExtension.ExtensionId,
                    ProviderType,
                    identity.ExternalId,
                    cancellationToken).ConfigureAwait(false);
            }

            if (user is null || !user.Enabled || user.LockedUntil > timeProvider.GetUtcNow().UtcDateTime ||
                user.ExtensionId != LdapExtension.ExtensionId || user.ProviderType != ProviderType ||
                user.ExternalId != identity.ExternalId)
            {
                logger.LogInformation(
                    "Magpie refused the LDAP user {Username}. The account does not exist and cannot be created, " +
                    "or it is disabled or locked",
                    identity.Username);
                return null;
            }

            if (user.Role != identity.Role)
            {
                var changed = await users.SetRoleAsync(
                    user.Id,
                    identity.Role,
                    user.Id,
                    cancellationToken).ConfigureAwait(false);
                if (!changed)
                {
                    logger.LogInformation(
                        "Magpie refused the LDAP user {Username} because the role could not change to {Role}",
                        identity.Username,
                        identity.Role);
                    return null;
                }
            }

            var current = await users.GetAuthenticationUserAsync(user.Id, cancellationToken).ConfigureAwait(false);
            return current is { Enabled: true } && !(current.LockedUntil > timeProvider.GetUtcNow().UtcDateTime) &&
                current.Role == identity.Role && current.ExtensionId == LdapExtension.ExtensionId &&
                current.ProviderType == ProviderType && current.ExternalId == identity.ExternalId ? current : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "LDAP authentication did not complete.");
            return null;
        }
    }
}
