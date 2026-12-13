using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions;
using Magpie.Abstractions.Repositories;
using Magpie.Abstractions.Security;
using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Paging;
using Magpie.Models.Security;
using Magpie.Sdk.Security;
using Magpie.Sdk.Services;

using Microsoft.EntityFrameworkCore;

namespace Magpie.Core.Security;

internal sealed class UserService(
    IUserRepository users,
    IRefreshTokenRepository refreshTokens,
    IPasswordHasher passwordHasher,
    IPasswordPolicy passwordPolicy,
    ITransactionManager transactionManager,
    TimeProvider timeProvider) : IUserService
{
    internal static readonly Guid SystemUserId = new("11111111-1111-1111-1111-111111111111");
    private const string LocalProviderType = "local";

    private static bool IsSystemAccount(User user) =>
        string.Equals(user.Username, "system", StringComparison.Ordinal) &&
        string.Equals(user.ProviderType, "system", StringComparison.Ordinal);

    public async Task<PagedList<User>> QueryAsync(
        UserQuery query,
        PagingParameter paging,
        SortParameter? sort,
        CancellationToken cancellationToken = default)
    {
        return await users.QueryAsync(query, paging, sort, cancellationToken).ConfigureAwait(false);
    }

    public async Task<User?> GetAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return await users.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<User?> CreateAsync(
        LocalUserCreate create,
        Guid callerUserId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(create.Username))
        {
            throw new MagpieException("Username is required.");
        }

        var username = create.Username.Trim();
        var hashed = await HashPasswordAsync(create.Password, cancellationToken).ConfigureAwait(false);

        if (await FindByUsernameAsync(username, cancellationToken).ConfigureAwait(false) is not null)
        {
            return null;
        }

        return await users
            .CreateAsync(
                new User
                {
                    Username = username,
                    ProviderType = LocalProviderType,
                    Role = create.Role,
                    PasswordHash = hashed.Hash,
                    PasswordSalt = hashed.Salt,
                    Enabled = create.Enabled,
                    CreatedAt = timeProvider.GetUtcNow().UtcDateTime,
                },
                callerUserId,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<User?> CreateExternalAsync(
        ExternalUserCreate create,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(create);
        ArgumentException.ThrowIfNullOrWhiteSpace(create.ProviderType);
        ArgumentException.ThrowIfNullOrWhiteSpace(create.ExternalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(create.Username);
        if (create.ExtensionId == Guid.Empty || !Enum.IsDefined(create.Role) ||
            string.Equals(create.ProviderType, LocalProviderType, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(create.ProviderType, "system", StringComparison.OrdinalIgnoreCase))
        {
            throw new MagpieException("The external account provider or role is invalid.");
        }

        var existing = await FindExternalAsync(create, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        var username = create.Username.Trim();
        try
        {
            return await transactionManager.ExecuteWithTransactionAsync<User?>(
                async token =>
                {
                    await users.LockAuthorizationAsync(SystemUserId, token).ConfigureAwait(false);
                    var registered = await FindExternalAsync(create, token).ConfigureAwait(false);
                    if (registered is not null ||
                        await FindByUsernameAsync(username, token).ConfigureAwait(false) is not null)
                    {
                        return registered;
                    }

                    return await users.CreateAsync(
                        new User
                        {
                            Id = Guid.NewGuid(),
                            ExtensionId = create.ExtensionId,
                            ProviderType = create.ProviderType,
                            ExternalId = create.ExternalId,
                            Username = username,
                            Email = create.Email,
                            Role = create.Role,
                            Enabled = true
                        },
                        null,
                        token).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            existing = await FindExternalAsync(create, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return existing;
            }

            if (await FindByUsernameAsync(username, cancellationToken).ConfigureAwait(false) is not null)
            {
                return null;
            }

            throw;
        }
    }

    private Task<User?> FindExternalAsync(ExternalUserCreate create, CancellationToken cancellationToken)
    {
        return FindExternalAsync(create.ExtensionId, create.ProviderType, create.ExternalId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<User?> FindExternalAsync(
        Guid extensionId,
        string providerType,
        string externalId,
        CancellationToken cancellationToken = default)
    {
        const int pageSize = 1000;
        var pageNumber = 1;
        while (true)
        {
            var page = await users.QueryAsync(
                new UserQuery { ProviderType = providerType, ExternalId = externalId },
                new PagingParameter { PageNumber = pageNumber, PageSize = pageSize },
                null,
                cancellationToken).ConfigureAwait(false);

            // The database collation can match a case variant of the external identity.
            var match = page.Items.SingleOrDefault(user =>
                user.ExtensionId == extensionId &&
                string.Equals(user.ProviderType, providerType, StringComparison.Ordinal) &&
                string.Equals(user.ExternalId, externalId, StringComparison.Ordinal));
            if (match is not null || (long)pageNumber * pageSize >= page.TotalItems)
            {
                return match;
            }

            pageNumber++;
        }
    }

    /// <inheritdoc />
    public Task<bool> SetRoleAsync(
        Guid userId,
        Role role,
        Guid callerUserId,
        CancellationToken cancellationToken = default)
    {
        return PatchAsync(userId, new UserPatch { Role = new() { Value = role } }, callerUserId, cancellationToken);
    }

    public async Task<bool> PatchAsync(
        Guid userId,
        UserPatch patch,
        Guid callerUserId,
        CancellationToken cancellationToken = default)
    {
        return await transactionManager.ExecuteWithTransactionAsync(
            async token =>
            {
                await users.LockAuthorizationAsync(userId, token).ConfigureAwait(false);
                var user = await users.GetByIdAsync(userId, token).ConfigureAwait(false);
                if (user is null || IsSystemAccount(user))
                {
                    return false;
                }

                var resultingRole = patch.Role?.Value ?? user.Role;
                var resultingEnabled = patch.Enabled?.Value ?? user.Enabled;
                var authorizationChanged = resultingRole != user.Role || resultingEnabled != user.Enabled;
                if (authorizationChanged && await WouldRemoveLastEnabledAdminAsync(
                    user,
                    resultingRole,
                    resultingEnabled,
                    token)
                    .ConfigureAwait(false))
                {
                    return false;
                }

                var patched = await users
                    .PatchAsync(patch with { Id = userId }, callerUserId, token)
                    .ConfigureAwait(false);
                if (patched && authorizationChanged)
                {
                    await refreshTokens.DeleteByUserAsync(userId, token).ConfigureAwait(false);
                }

                return patched;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(Guid userId, Guid callerUserId, CancellationToken cancellationToken = default)
    {
        return await transactionManager.ExecuteWithTransactionAsync(async token =>
        {
            await users.LockAuthorizationAsync(userId, token).ConfigureAwait(false);
            var user = await users.GetByIdAsync(userId, token).ConfigureAwait(false);
            if (user is null || IsSystemAccount(user))
            {
                return false;
            }

            if (await WouldRemoveLastEnabledAdminAsync(user, user.Role, enabled: false, token).ConfigureAwait(false))
            {
                return false;
            }

            return await users.DeleteAsync(userId, callerUserId, token).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> UnlockAsync(Guid userId, Guid callerUserId, CancellationToken cancellationToken = default)
    {
        var user = await users.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (user is null || IsSystemAccount(user))
        {
            return false;
        }

        if (user.LockedUntil is null && user.FailedLoginAttempts == 0)
        {
            return true;
        }

        return await users.ResetLockoutAsync(userId, callerUserId, cancellationToken).ConfigureAwait(false);
    }

    public Task<User?> GetProfileAsync(Guid callerUserId, CancellationToken cancellationToken = default) =>
        GetAsync(callerUserId, cancellationToken);

    public async Task<bool> UpdateProfileAsync(
        UserPatch patch,
        Guid callerUserId,
        CancellationToken cancellationToken = default)
    {
        if (patch.Role is not null || patch.Enabled is not null)
        {
            return false;
        }

        return await users
            .PatchAsync(patch with { Id = callerUserId }, callerUserId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> ChangePasswordAsync(
        Guid userId,
        PasswordChange change,
        Guid callerUserId,
        bool callerIsAdmin,
        CancellationToken cancellationToken = default)
    {
        if (!callerIsAdmin && callerUserId != userId)
        {
            return false;
        }

        var user = await users.GetByIdAsync(userId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return false;
        }

        if (!callerIsAdmin)
        {
            if (string.IsNullOrEmpty(change.CurrentPassword))
            {
                return false;
            }

            var verified = await VerifyPasswordAsync(user, change.CurrentPassword, cancellationToken)
                .ConfigureAwait(false);
            if (!verified)
            {
                return false;
            }
        }

        return await SetPasswordAsync(userId, change.NewPassword, callerUserId, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<User?> GetAuthenticationUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return users.GetByIdAsync(userId, cancellationToken);
    }

    public async Task<User?> GetAuthenticationUserAsync(string username, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        return await FindByUsernameAsync(username, cancellationToken).ConfigureAwait(false);
    }

    private async Task<User?> FindByUsernameAsync(string username, CancellationToken cancellationToken)
    {
        var matches = await users.QueryAsync(
            new UserQuery { Username = username },
            new() { PageNumber = 1, PageSize = 1 },
            null,
            cancellationToken).ConfigureAwait(false);
        return matches.Items.SingleOrDefault();
    }

    /// <inheritdoc />
    public Task RecordSignInAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return users.ClearFailedLoginsAsync(userId, cancellationToken);
    }

    public async Task<bool> VerifyPasswordAsync(
        User user,
        string password,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (string.IsNullOrEmpty(password) ||
            string.IsNullOrEmpty(user.PasswordHash) ||
            string.IsNullOrEmpty(user.PasswordSalt))
        {
            return false;
        }

        return await passwordHasher
            .VerifyPasswordAsync(password, user.PasswordHash, user.PasswordSalt, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> SetPasswordAsync(
        Guid userId,
        string newPassword,
        Guid? actingUserId,
        CancellationToken cancellationToken = default)
    {
        var hashed = await HashPasswordAsync(newPassword, cancellationToken).ConfigureAwait(false);
        return await users
            .SetPasswordAsync(userId, hashed.Hash, hashed.Salt, actingUserId, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<HashedPassword> HashPasswordAsync(string password, CancellationToken cancellationToken)
    {
        var policyResult = await passwordPolicy
            .ValidatePasswordAsync(password, cancellationToken)
            .ConfigureAwait(false);
        if (!policyResult.IsValid)
        {
            throw new MagpieException(string.Join(" ", policyResult.ValidationErrors));
        }

        return await passwordHasher.HashPasswordAsync(password, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> WouldRemoveLastEnabledAdminAsync(
        User user,
        Role role,
        bool enabled,
        CancellationToken cancellationToken)
    {
        if (IsSystemAccount(user) ||
            user is not { Role: Role.Admin, Enabled: true } ||
            (role == Role.Admin && enabled))
        {
            return false;
        }

        const int pageSize = 500;
        var pageNumber = 1;
        while (true)
        {
            var page = await users.QueryAsync(
                new UserQuery { Role = Role.Admin, Enabled = true },
                new() { PageNumber = pageNumber, PageSize = pageSize },
                null,
                cancellationToken).ConfigureAwait(false);
            var pageItems = page.Items.ToList();
            if (pageItems.Any(candidate => !IsSystemAccount(candidate) && candidate.Id != user.Id))
            {
                return false;
            }

            if (pageItems.Count < pageSize)
            {
                return true;
            }

            pageNumber++;
        }
    }
}
