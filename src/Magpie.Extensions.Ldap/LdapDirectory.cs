using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models.Enums;

using Novell.Directory.Ldap;

namespace Magpie.Extensions.Ldap;

internal sealed class LdapDirectory(ILdapConnectionFactory connections) : ILdapDirectory
{
    private static readonly SemaphoreSlim Slots = new(4);

    public async Task<LdapIdentity?> AuthenticateAsync(
        LdapSettings settings,
        string username,
        string password,
        CancellationToken cancellationToken)
    {
        settings.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
        {
            await Slots.WaitAsync(waiting.Token).ConfigureAwait(false);
        }

        try
        {
            return await RunOnOwnThreadAsync(() => FindIdentityAsync(settings, username, password, timeout.Token))
                .ConfigureAwait(false);
        }
        finally
        {
            Slots.Release();
        }
    }

    public async Task<string?> FindProblemAsync(LdapSettings settings, CancellationToken cancellationToken)
    {
        if (settings.FindProblem() is { } problem)
        {
            return problem;
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        return await RunOnOwnThreadAsync(() => FindDirectoryProblemAsync(settings, timeout.Token))
            .ConfigureAwait(false);
    }

    private static Task<T> RunOnOwnThreadAsync<T>(Func<Task<T>> operation)
    {
        return Task.Factory.StartNew(
            () => operation().GetAwaiter().GetResult(),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private async Task<string?> FindDirectoryProblemAsync(LdapSettings settings, CancellationToken token)
    {
        using var directory = Connect(settings, token);
        try
        {
            await BindAsync(directory, settings, settings.BindDn, settings.BindPassword, token).ConfigureAwait(false);
        }
        catch (LdapException ex) when (ex.ResultCode is LdapException.InvalidDnSyntax or
            LdapException.NoSuchObject)
        {
            return "The directory rejected the bind DN or the bind password.";
        }

        var loginAttributes = settings.LoginAttributes.Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(attribute => $"({attribute}=*)");
        LdapEntry? user;
        try
        {
            var users = await directory.SearchAsync(
                settings.BaseDn,
                LdapConnection.ScopeSub,
                $"(&{settings.UserFilter}(|{string.Concat(loginAttributes)}))",
                [settings.UsernameAttribute, settings.IdAttribute],
                false,
                Limit(settings, 1),
                token).ConfigureAwait(false);
            user = await ReadNextAsync(users, token).ConfigureAwait(false);
            if (user is null)
            {
                await directory.ReadAsync(settings.BaseDn, ["1.1"], Limit(settings), token).ConfigureAwait(false);
            }
        }
        catch (LdapException ex) when (IsMissingEntry(ex))
        {
            return DescribeMissingEntry(settings.BaseDn);
        }

        if (user is null)
        {
            return "The user filter matches no entry with a login attribute below the base DN.";
        }

        if (FindIdentityProblem(settings, user) is { } problem)
        {
            return problem;
        }

        if (settings.RoleBaseDn.Length > 0)
        {
            try
            {
                var roleBase = await directory.ReadAsync(settings.RoleBaseDn, ["1.1"], Limit(settings), token)
                    .ConfigureAwait(false);
                if (roleBase is null)
                {
                    return DescribeMissingEntry(settings.RoleBaseDn);
                }
            }
            catch (LdapException ex) when (IsMissingEntry(ex))
            {
                return DescribeMissingEntry(settings.RoleBaseDn);
            }
        }

        foreach (var filter in new[]
        {
            settings.ViewerFilter,
            settings.RequesterFilter,
            settings.ManagerFilter,
            settings.AdminFilter
        }.Where(filter => filter.Length > 0))
        {
            var matches = await SearchRoleAsync(directory, settings, filter, "magpie", user.Dn, token)
                .ConfigureAwait(false);
            await ReadNextAsync(matches, token).ConfigureAwait(false);
        }

        await EnsureConnectedAsync(directory, settings, user.Dn, token).ConfigureAwait(false);
        return null;
    }

    private bool IsMissingEntry(LdapException exception)
    {
        return exception.ResultCode is LdapException.NoSuchObject or LdapException.InvalidDnSyntax or
            LdapException.Referral;
    }

    private string DescribeMissingEntry(string dn)
    {
        return $"The directory has no entry {dn}, or the bind DN cannot read it.";
    }

    private LdapSearchConstraints Limit(LdapSettings settings, int maxResults = 0)
    {
        return new() { MaxResults = maxResults, TimeLimit = settings.TimeoutSeconds * 1000 };
    }

    private async Task BindAsync(
        ILdapConnection connection,
        LdapSettings settings,
        string dn,
        string password,
        CancellationToken cancellationToken)
    {
        await connection.BindAsync(dn, password, Limit(settings), cancellationToken)
            .ConfigureAwait(false);

        if (!connection.Bound)
        {
            throw new LdapException("The directory did not answer the bind.", LdapException.ConnectError, null);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task EnsureConnectedAsync(
        ILdapConnection connection,
        LdapSettings settings,
        string dn,
        CancellationToken cancellationToken)
    {
        if (await connection.ReadAsync(dn, ["1.1"], Limit(settings), cancellationToken).ConfigureAwait(false) is null)
        {
            throw new LdapException($"The directory returned no entry for {dn}.", LdapException.ConnectError, null);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private Task<ILdapSearchResults> SearchRoleAsync(
        ILdapConnection directory,
        LdapSettings settings,
        string filter,
        string username,
        string dn,
        CancellationToken cancellationToken)
    {
        return directory.SearchAsync(
            settings.RoleBaseDn.Length == 0 ? dn : settings.RoleBaseDn,
            settings.RoleBaseDn.Length == 0 ? LdapConnection.ScopeBase : LdapConnection.ScopeSub,
            LdapFilters.Role(filter, username, dn),
            ["1.1"],
            false,
            Limit(settings, 1),
            cancellationToken);
    }

    private async Task<LdapEntry?> ReadNextAsync(ILdapSearchResults results, CancellationToken cancellationToken)
    {
        while (await results.HasMoreAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await results.NextAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (LdapReferralException ex) when (ex.LdapErrorMessage is null)
            {
                continue;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return null;
    }

    private string? FindIdentityProblem(LdapSettings settings, LdapEntry entry)
    {
        var missing = string.IsNullOrWhiteSpace(entry.GetOrDefault(settings.UsernameAttribute)?.StringValue)
            ? settings.UsernameAttribute
            : entry.GetOrDefault(settings.IdAttribute)?.ByteValue is not { Length: > 0 }
                ? settings.IdAttribute
                : null;
        return missing is null
            ? null
            : $"The entry {entry.Dn} has no value for the attribute {missing}. Check the attribute name, or exclude " +
                "the entry with the user filter.";
    }

    private async Task<LdapIdentity?> FindIdentityAsync(
        LdapSettings settings,
        string username,
        string password,
        CancellationToken token)
    {
        using var directory = Connect(settings, token);
        await BindAsync(directory, settings, settings.BindDn, settings.BindPassword, token).ConfigureAwait(false);
        var attributes = new[] { settings.UsernameAttribute, settings.IdAttribute, settings.EmailAttribute }
            .Where(attribute => attribute.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var results = await directory.SearchAsync(
            settings.BaseDn,
            LdapConnection.ScopeSub,
            LdapFilters.User(settings, username),
            attributes,
            false,
            Limit(settings, 2),
            token).ConfigureAwait(false);
        var entry = await ReadNextAsync(results, token).ConfigureAwait(false);
        if (entry is null || await ReadNextAsync(results, token).ConfigureAwait(false) is not null)
        {
            return null;
        }

        if (FindIdentityProblem(settings, entry) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        var name = entry.Get(settings.UsernameAttribute).StringValue;
        var id = entry.Get(settings.IdAttribute).ByteValue;
        using (var userConnection = Connect(settings, token))
        {
            try
            {
                await BindAsync(userConnection, settings, entry.Dn, password, token).ConfigureAwait(false);
            }
            catch (LdapException ex) when (ex.ResultCode == LdapException.InvalidCredentials)
            {
                return null;
            }
        }

        var role = Role.Viewer;
        foreach (var (filter, candidate) in new[]
        {
            (settings.ViewerFilter, Role.Viewer),
            (settings.RequesterFilter, Role.Requester),
            (settings.ManagerFilter, Role.Manager),
            (settings.AdminFilter, Role.Admin)
        })
        {
            if (filter.Length == 0)
            {
                continue;
            }

            var matches = await SearchRoleAsync(directory, settings, filter, name, entry.Dn, token)
                .ConfigureAwait(false);
            if (await ReadNextAsync(matches, token).ConfigureAwait(false) is not null)
            {
                role = candidate;
            }
        }

        var roleBaseDn = settings.RoleBaseDn.Length == 0 ? entry.Dn : settings.RoleBaseDn;
        await EnsureConnectedAsync(directory, settings, roleBaseDn, token).ConfigureAwait(false);
        var email = settings.EmailAttribute.Length == 0
            ? null
            : entry.GetOrDefault(settings.EmailAttribute)?.StringValue;
        return new LdapIdentity(Convert.ToBase64String(id), name, email, role);
    }

    private ILdapConnection Connect(LdapSettings settings, CancellationToken cancellationToken)
    {
        var connection = connections.Create();
        try
        {
            connection.ConnectAsync(settings.Host, settings.Port, cancellationToken).GetAwaiter().GetResult();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
