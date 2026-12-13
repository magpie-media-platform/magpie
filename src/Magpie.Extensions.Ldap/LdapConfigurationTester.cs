using System;
using System.Collections.Generic;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models;
using Magpie.Models.Api;
using Magpie.Sdk.Configuration;

using Microsoft.Extensions.Logging;

using Novell.Directory.Ldap;

namespace Magpie.Extensions.Ldap;

internal sealed class LdapConfigurationTester(
    ILdapDirectory directory,
    ILogger<LdapConfigurationTester> logger) : IExtensionConfigurationTester
{
    public Guid ExtensionId => LdapExtension.ExtensionId;

    public string SettingsGroupName => LdapExtension.GroupName;

    public async Task<ConfigurationTestResult> TestConfigurationAsync(
        IReadOnlyDictionary<string, string> settings,
        CancellationToken cancellationToken)
    {
        try
        {
            var problem = await directory.FindProblemAsync(LdapSettings.Parse(settings), cancellationToken)
                .ConfigureAwait(false);
            if (problem is not null)
            {
                return new ConfigurationTestResult
                {
                    Success = false,
                    Message = problem,
                    FailureKind = ConfigurationFailureKind.Fatal
                };
            }

            return new ConfigurationTestResult
            {
                Success = true,
                Message = "Encrypted LDAP connection, service account bind, base DN lookup, and filters succeeded."
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The LDAP connection test failed.");
            return new ConfigurationTestResult
            {
                Success = false,
                Message = ex switch
                {
                    LdapException
                    {
                        ResultCode: LdapException.InvalidCredentials or LdapException.InappropriateAuthentication
                    } =>
                        "The directory rejected the bind DN or the bind password. See the server log for details.",
                    LdapException { ResultCode: LdapException.FilterError } =>
                        "An LDAP filter is not valid. Check the user filter and the role bindings.",
                    AuthenticationException =>
                        "The encrypted connection failed. Check that the port is the LDAPS port, and that the " +
                        "certificate is trusted and valid for this host name.",
                    OperationCanceledException or
                        LdapException { ResultCode: LdapException.LdapTimeout or LdapException.ConnectError } =>
                        "The directory did not answer. Check the host, the timeout, and that the port is the LDAPS port.",
                    _ => "The directory refused the request. See the server log for details."
                },
                FailureKind = ConfigurationFailureKind.Fatal
            };
        }
    }
}
