using System;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Sdk.Api;
using Magpie.Sdk.Services;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Magpie.Extensions.OpenIdConnect;

internal sealed class AccountSignIn(
    IUserService users,
    ITokenService tokens,
    TimeProvider timeProvider,
    ILogger<AccountSignIn> logger)
{
    private const string RefreshCookieName = "magpie.refresh";
    private const string RefreshCookiePath = "/api/auth";

    public async Task<bool> SignInAsync(
        HttpContext context,
        ClaimsPrincipal principal,
        OpenIdConnectSettings settings,
        CancellationToken cancellationToken)
    {
        var subject = principal.FindFirst("sub");
        var username = principal.FindFirst(settings.UsernameClaim)?.Value.Trim();
        if (string.IsNullOrEmpty(subject?.Value) || string.IsNullOrEmpty(username))
        {
            logger.LogWarning(
                "OpenID Connect sign-in was rejected because the identity has no subject or {UsernameClaim} claim",
                settings.UsernameClaim);
            return false;
        }

        var role = settings.ResolveRole(principal.FindAll(settings.RoleClaim).Select(claim => claim.Value));

        var externalId = JsonSerializer.Serialize(new[] { subject.Issuer, subject.Value });
        var user = settings.AutoRegister
            ? await users.CreateExternalAsync(
                new ExternalUserCreate
                {
                    ExtensionId = Constants.ExtensionId,
                    ProviderType = Constants.ProviderType,
                    ExternalId = externalId,
                    Username = username,
                    Email = settings.EmailClaim.Length > 0 ? principal.FindFirst(settings.EmailClaim)?.Value : null,
                    Role = role
                },
                cancellationToken).ConfigureAwait(false)
            : await users.FindExternalAsync(
                Constants.ExtensionId,
                Constants.ProviderType,
                externalId,
                cancellationToken).ConfigureAwait(false);
        if (!CanSignIn(user, externalId))
        {
            logger.LogInformation(
                "OpenID Connect user {Username} has no usable linked account, or the username belongs to another account",
                username);
            return false;
        }

        if (user!.Role != role &&
            !await users.SetRoleAsync(
                user.Id,
                role,
                user.Id,
                cancellationToken).ConfigureAwait(false))
        {
            logger.LogWarning("OpenID Connect user {Username} could not change to role {Role}", username, role);
            return false;
        }

        var current = await users.GetAuthenticationUserAsync(user.Id, cancellationToken).ConfigureAwait(false);
        if (!CanSignIn(current, externalId) || current!.Role != role)
        {
            return false;
        }

        await users.RecordSignInAsync(current.Id, cancellationToken).ConfigureAwait(false);
        var accessToken = await tokens.GenerateAccessTokenAsync(current, cancellationToken).ConfigureAwait(false);
        var refreshToken = await tokens
            .GenerateRefreshTokenAsync(current.Id, accessToken.Jti, cancellationToken)
            .ConfigureAwait(false);
        context.Response.Cookies.Append(
            AuthenticationCookies.GetName(RefreshCookieName, context.Request),
            refreshToken.Token,
            new CookieOptions
            {
                HttpOnly = true,
                Secure = context.Request.IsHttps,
                SameSite = SameSiteMode.Strict,
                Path = RefreshCookiePath,
                Expires = refreshToken.ExpiresAt,
                IsEssential = true,
            });
        logger.LogInformation(
            "OpenID Connect user {Username} signed in with role {Role}",
            current.Username,
            current.Role);
        return true;
    }

    private static bool CanMatch(User user, string externalId)
    {
        return user.ExtensionId == Constants.ExtensionId &&
        string.Equals(user.ProviderType, Constants.ProviderType, StringComparison.Ordinal) &&
        string.Equals(user.ExternalId, externalId, StringComparison.Ordinal);
    }

    private bool CanSignIn(User? user, string externalId)
    {
        return user is { Enabled: true } &&
        !(user.LockedUntil > timeProvider.GetUtcNow().UtcDateTime) &&
        CanMatch(user, externalId);
    }
}
