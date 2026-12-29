using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Sdk.Diagnostics;

namespace Magpie.Extensions.Sabnzbd;

internal sealed class SabnzbdCategoryDiagnostic(ISabnzbdClient api) : IDiagnosticCheck
{
    public const string Id = "sabnzbd.config.category-missing";

    public string DiagnosticCheckId => Id;

    public string Category => "Download Clients";

    public async Task<IReadOnlyList<DiagnosticFinding>> RunAsync(
        DiagnosticContext context,
        CancellationToken cancellationToken = default)
    {
        var findings = new List<DiagnosticFinding>();
        foreach (var client in context.DownloadClients)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!client.Enabled ||
                !string.Equals(
                    client.ProviderType,
                    Constants.ProviderTypeId,
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            SabnzbdSettings settings;
            IReadOnlyList<string> categories;
            try
            {
                settings = SabnzbdSettings.Parse(client.Settings);
                categories = await api.GetCategoriesAsync(settings, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ArgumentException or HttpRequestException or JsonException or
                SabnzbdAuthenticationException ||
                ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                continue;
            }

            if (categories.Contains(settings.Category, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            findings.Add(new DiagnosticFinding
            {
                DiagnosticCheckId = Id,
                Severity = DiagnosticFindingSeverity.Info,
                Title = $"SABnzbd client {client.Name} has no category named {settings.Category}",
                Detail = $"Add the category {settings.Category} in SABnzbd or select an existing category in Magpie.",
                AffectedEntity = $"DownloadClient:{client.Id}",
            });
        }

        return findings;
    }
}
