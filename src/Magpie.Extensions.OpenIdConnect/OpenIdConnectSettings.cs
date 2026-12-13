using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

using Magpie.Models.Enums;

namespace Magpie.Extensions.OpenIdConnect;

internal sealed record OpenIdConnectSettings
{
    public bool Enabled { get; set; }

    public required string DisplayName { get; set; }

    public required string Authority { get; set; }

    public required string ClientId { get; set; }

    public required string ClientSecret { get; set; }

    public string? SecretProblem { get; set; }

    public required string Scopes { get; set; }

    public required string UsernameClaim { get; set; }

    public required string EmailClaim { get; set; }

    public required string RoleClaim { get; set; }

    public required string RequesterValues { get; set; }

    public required string ManagerValues { get; set; }

    public required string AdminValues { get; set; }

    public bool AutoRegister { get; set; }

    public bool IsUsable =>
        Enabled &&
        Uri.TryCreate(Authority, UriKind.Absolute, out _) &&
        Authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
        ClientId.Length > 0 &&
        ClientSecret.Length > 0 &&
        UsernameClaim.Length > 0;

    internal string Fingerprint()
    {
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
    }

    public IEnumerable<string> ScopeList()
    {
        return Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Append("openid")
            .Distinct(StringComparer.Ordinal);
    }

    public Role ResolveRole(IEnumerable<string> claimValues)
    {
        var values = claimValues.ToHashSet(StringComparer.Ordinal);
        foreach (var (role, binding) in new[]
        {
            (Role.Admin, AdminValues),
            (Role.Manager, ManagerValues),
            (Role.Requester, RequesterValues)
        })
        {
            if (Matches(binding, values))
            {
                return role;
            }
        }

        return Role.Viewer;
    }

    private static bool Matches(string binding, HashSet<string> values)
    {
        return binding.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(values.Contains);
    }
}
