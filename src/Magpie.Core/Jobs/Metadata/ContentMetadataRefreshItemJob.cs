using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions;
using Magpie.Abstractions.Repositories;
using Magpie.Core.Content;
using Magpie.Core.Events;
using Magpie.Core.Observability;
using Magpie.Models;
using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Filtering;
using Magpie.Models.Jobs;
using Magpie.Sdk.Content;
using Magpie.Sdk.Events;
using Magpie.Sdk.Jobs;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Logging;

namespace Magpie.Core.Jobs.Metadata;

internal sealed class ContentMetadataRefreshItemJob(
    IEnumerable<IContentHierarchyMetadataProvider> metadataProviders,
    IContentHierarchyItemRepository contentHierarchyItemRepository,
    IMetadataContainerRepository metadataContainerRepository,
    ISubjectRepository subjectRepository,
    IEventBus eventBus,
    IContentTypeRegistry contentTypeRegistry,
    ITransactionManager transactionManager,
    IJobManager jobManager,
    ILibraryImportCandidateRepository libraryImportCandidateRepository,
    ISubjectKindRegistry subjectKindRegistry,
    TimeProvider timeProvider,
    ILogger<ContentMetadataRefreshItemJob> logger,
    IProgressReporter progressReporter) : IJob
{
    private sealed record ContributionReplacement(
        IReadOnlyList<MetadataContribution> ExistingProviderContributions,
        MetadataContribution Contribution,
        IReadOnlyList<SubjectRelationshipDefinition> SubjectRelationships);

    private sealed record ResolvedSubject(
        SubjectRelationshipDefinition Definition,
        Guid MetadataContainerId,
        IReadOnlyList<(string Source, string Value)> ExternalIds);

    private sealed record ProviderChildDefinition(string ProviderType, ChildHierarchyDefinition Definition);

    private sealed record ProviderFetchResult(
        IContentHierarchyMetadataProvider Provider,
        ContentHierarchyMetadataResult? Result,
        Exception? Exception);

    public static readonly JobSpec Spec = new()
    {
        JobType = MagpieJobs.Types.ContentMetadataRefreshItem,
        DisplayName = "Content metadata refresh item",
        Description = "Refreshes the metadata of a content item.",
        Category = "Content",
        Scope = JobScope.Content,
        Enabled = true,
        OnDemand = true,
        FailurePolicy = JobFailurePolicy.Retry,
        SupportedTriggerModes = [JobTriggerMode.Manual, JobTriggerMode.Schedule, JobTriggerMode.Event],
        RequesterTriggerModes = [JobTriggerMode.Schedule, JobTriggerMode.Event],
        ConcurrencyScope = ConcurrencyScope.PerTarget,
        LockPartitionFields = [MagpieJobs.Parameters.ContentHierarchyItemId],
        LockPartitionEventContextKeys = new Dictionary<string, string>
        {
            [MagpieJobs.Parameters.ContentHierarchyItemId] = MagpieEvents.Keys.ContentHierarchyItemId
        },
        Parameters =
        [
            new(
                MagpieJobs.Parameters.ContentHierarchyItemId,
                "The content hierarchy item id to refresh.",
                DataType.String,
                true,
                null)
            {
                ValidateValue = value => string.IsNullOrWhiteSpace(value) || Guid.TryParse(value, out _)
                    ? null : "must be a valid GUID."
            }
        ],
    };

    private const string PathOriginSetting = "content.path.origin";

    private const string GeneratedPathOrigin = "Generated";

    private const string NoMetadataReturnedStatus =
        "No metadata provider returned metadata, so the refresh made no changes.";

    private const string NoProviderMatchedStatus =
        "No metadata provider handles this content type, so the refresh made no changes.";

    private const string ProviderFailedStatus = "A metadata provider failed.";

    private const MetadataField NameLikeFallbackIdentityFields =
        MetadataField.Title | MetadataField.OriginalTitle | MetadataField.SortTitle;

    private static readonly MetadataField[] SupportedFallbackIdentityFields =
    [
        MetadataField.Title,
        MetadataField.OriginalTitle,
        MetadataField.SortTitle,
        MetadataField.Language,
        MetadataField.Overview,
        MetadataField.PublishDate,
        MetadataField.Duration,
        MetadataField.SequenceNumber,
        MetadataField.ProductionStatus,
        MetadataField.Established,
        MetadataField.Dissolved,
        MetadataField.BirthDate,
        MetadataField.DeathDate
    ];

    private static readonly MetadataField SupportedFallbackIdentityFieldMask =
        SupportedFallbackIdentityFields.Aggregate(MetadataField.None, (all, field) => all | field);

    private static Guid ResolveContentHierarchyItemId(JobContext context)
    {
        if (context.Parameters.TryGetValue(
            MagpieJobs.Parameters.ContentHierarchyItemId,
            out var rawParameter) && !string.IsNullOrWhiteSpace(rawParameter))
        {
            if (!Guid.TryParse(rawParameter, out var parsed))
            {
                throw new ArgumentException("The content item ID has an invalid format.");
            }

            return parsed;
        }

        throw new ArgumentException("A content item ID is required.");
    }

    private static string? ResolveCanonicalTitle(IEnumerable<MetadataContribution> contributions)
    {
        return (
            from c in contributions
            where !string.IsNullOrWhiteSpace(c.Title)
            orderby c.Ordinal
            select c.Title!.Trim())
            .FirstOrDefault();
    }

    private static ContentHierarchyItem? FindMatchingChild(
        ChildHierarchyDefinition definition,
        IReadOnlyList<ContentHierarchyItem> existingChildren)
    {
        if (!string.IsNullOrWhiteSpace(definition.AlignmentKey))
        {
            var alignmentMatch = existingChildren.FirstOrDefault(child => string.Equals(
                child.AlignmentKey,
                definition.AlignmentKey,
                StringComparison.Ordinal));
            if (alignmentMatch is not null)
            {
                return alignmentMatch;
            }
        }

        foreach (var (source, value) in definition.ExternalIds)
        {
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var externalIdMatch = existingChildren.FirstOrDefault(child =>
                child.MetadataContainer?.Contributions.Any(contribution => contribution.ExternalIds.Any(
                    externalId => string.Equals(externalId.Source, source, StringComparison.Ordinal) &&
                        string.Equals(externalId.Value, value, StringComparison.Ordinal))) == true);
            if (externalIdMatch is not null)
            {
                return externalIdMatch;
            }
        }

        return existingChildren.FirstOrDefault(child =>
            string.Equals(child.Level, definition.Level, StringComparison.Ordinal) &&
            string.Equals(child.Slug, definition.Slug, StringComparison.Ordinal));
    }

    private static void InitializeContentPath(
        ContentHierarchyItem item,
        IContentTypeRegistry registry,
        int? year = null)
    {
        var level = registry.GetDefinitionFor(item.ContentType)?.LevelDefinitions
            .FirstOrDefault(definition => definition.Slug == item.Level);
        var origin = item.Settings.TryGetValue(PathOriginSetting, out var value) ? value : null;
        if (level?.Subfolder is null ||
            !(string.Equals(origin, GeneratedPathOrigin, StringComparison.OrdinalIgnoreCase) ||
                origin is null && item.Path is null))
        {
            return;
        }

        var segment = (string.IsNullOrWhiteSpace(item.Name) ? item.Slug : item.Name).NormalizeContentPathSegment();
        if (segment.Length == 0)
        {
            segment = item.Slug;
        }

        item.Path = year is null ? segment : $"{segment} ({year.Value})";
        item.Settings[PathOriginSetting] = GeneratedPathOrigin;
    }

    private static async Task<ProviderFetchResult> InvokeProviderAsync(
        IContentHierarchyMetadataProvider provider,
        ContentHierarchyItem item,
        IReadOnlyList<MetadataContribution> existingContributions,
        IReadOnlyList<string>? ancestorLanguagePreferences,
        IReadOnlyList<MetadataContribution> ancestorMetadata,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        using var activity = ContentTelemetry.Source.StartActivity("magpie.metadata.provider_fetch");
        activity?.SetTag("magpie.provider.type", provider.ProviderType);

        try
        {
            var result = await provider.TryGetMetadataAsync(
                new MetadataFetchRequest
                {
                    Item = item,
                    ExistingMetadata = existingContributions,
                    AncestorLanguagePreferences = ancestorLanguagePreferences ?? [],
                    DefaultLanguagePreference = string.Empty,
                    AncestorMetadata = ancestorMetadata,
                },
                cancellationToken).ConfigureAwait(false);
            if (result?.Contribution is null)
            {
                logger.LogDebug("Provider {ProviderType} returned no contribution", provider.ProviderType);
            }

            activity?.SetTag("magpie.result.contribution_found", result?.Contribution is not null);

            return new ProviderFetchResult(provider, result, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            activity?.SetTag("error.type", ex.GetType().FullName);
            return new ProviderFetchResult(provider, null, ex);
        }
    }

    private static object? GetFallbackIdentityValue(MetadataContribution contribution, MetadataField field) =>
        field switch
        {
            MetadataField.Title => contribution.Title,
            MetadataField.OriginalTitle => contribution.OriginalTitle,
            MetadataField.SortTitle => contribution.SortTitle,
            MetadataField.Language => contribution.Language,
            MetadataField.Overview => contribution.Overview,
            MetadataField.PublishDate => contribution.PublishDate,
            MetadataField.Duration => contribution.Duration,
            MetadataField.SequenceNumber => contribution.SequenceNumber,
            MetadataField.ProductionStatus => contribution.ProductionStatus,
            MetadataField.Established => contribution.Established,
            MetadataField.Dissolved => contribution.Dissolved,
            MetadataField.BirthDate => contribution.BirthDate,
            MetadataField.DeathDate => contribution.DeathDate,
            _ => null
        };

    private static bool IsFallbackIdentityValuePresent(object? value) =>
        value is string text ? !string.IsNullOrWhiteSpace(text) : value is not null;

    private static MetadataField GetUnsupportedFallbackIdentityFields(MetadataField fields) =>
        fields & ~SupportedFallbackIdentityFieldMask;

    private static bool MatchesFallbackIdentity(
        MetadataField fields,
        MetadataContribution? incoming,
        MetadataContribution? existing)
    {
        if (incoming is null ||
            existing is null ||
            GetUnsupportedFallbackIdentityFields(fields) != MetadataField.None ||
            (fields & ~NameLikeFallbackIdentityFields) == MetadataField.None)
        {
            return false;
        }

        foreach (var field in SupportedFallbackIdentityFields)
        {
            if ((fields & field) == MetadataField.None)
            {
                continue;
            }

            var left = GetFallbackIdentityValue(incoming, field);
            var right = GetFallbackIdentityValue(existing, field);
            if (!IsFallbackIdentityValuePresent(left) ||
                !IsFallbackIdentityValuePresent(right) ||
                (left is string leftText && right is string rightText
                    ? !string.Equals(leftText.Trim(), rightText.Trim(), StringComparison.OrdinalIgnoreCase)
                    : !left!.Equals(right)))
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<KeyValuePair<string, string>> GetIncomingExternalIds(
        SubjectRelationshipDefinition definition) =>
        (definition.SubjectExternalIds ?? new Dictionary<string, string>())
            .Concat((definition.InitialSubjectContribution?.ExternalIds ?? [])
                .Where(id => !string.IsNullOrWhiteSpace(id.Source))
                .Select(id => new KeyValuePair<string, string>(id.Source!, id.Value)))
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            .Distinct();

    private static IReadOnlyList<(string Source, string Value)> GetExternalIds(
        SubjectRelationshipDefinition definition) =>
        GetIncomingExternalIds(definition)
            .Select(pair => (
                pair.Key.NormalizeExternalIdentifierName(),
                pair.Value.NormalizeExternalIdentifierValue()))
            .Distinct()
            .ToArray();

    private static IReadOnlyList<(string Source, string Value)> GetExternalIds(IEnumerable<ExternalId> externalIds) =>
        externalIds
            .Where(id => !string.IsNullOrWhiteSpace(id.Source) && !string.IsNullOrWhiteSpace(id.Value))
            .Select(id => (id.Source!.NormalizeExternalIdentifierName(), id.Value.NormalizeExternalIdentifierValue()))
            .Distinct()
            .ToArray();

    private static Guid NewSubjectId(SubjectRelationshipDefinition definition)
    {
        var providerType = definition.InitialSubjectContribution?.ProviderType?.NormalizeExternalIdentifierName();
        var providerId = string.IsNullOrEmpty(providerType)
            ? null
            : GetExternalIds(definition).FirstOrDefault(id => id.Source == providerType).Value;
        if (providerId is null)
        {
            return Guid.NewGuid();
        }

        var identity = $"{definition.SubjectKind}\n{providerType}\n{providerId}";
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 16));
    }

    private static bool HasExternalIdConflict(
        IReadOnlyList<(string Source, string Value)> incomingIds,
        IReadOnlyList<(string Source, string Value)> existingIds) =>
        incomingIds.Any(left => existingIds.Any(right =>
            string.Equals(left.Source, right.Source, StringComparison.Ordinal) && left.Value != right.Value));

    private static bool MatchesResolvedSubjectFallbackIdentity(
        SubjectRelationshipDefinition incoming,
        ResolvedSubject existing,
        MetadataField fallbackFields)
    {
        if (!string.Equals(incoming.SubjectKind, existing.Definition.SubjectKind, StringComparison.Ordinal))
        {
            return false;
        }

        return MatchesFallbackIdentity(
            fallbackFields,
            incoming.InitialSubjectContribution,
            existing.Definition.InitialSubjectContribution);
    }

    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken = default)
    {
        var itemId = ResolveContentHierarchyItemId(context);

        try
        {
            await RefreshAsync(
                itemId,
                context.ManualTriggerUserId,
                context.CorrelationId,
                progressReporter,
                context.ExecutionMode == JobExecutionMode.Immediate,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await HandOverWaitingImportsAsync(itemId).ConfigureAwait(false);
        }
    }

    private async Task HandOverWaitingImportsAsync(Guid itemId)
    {
        try
        {
            var waiting = await libraryImportCandidateRepository.QueryAsync(
                new LibraryImportCandidateQuery
                {
                    Status = LibraryImportCandidateStatus.Importing,
                    ContentHierarchyItemIds = [itemId]
                },
                new() { PageNumber = 1, PageSize = 1 },
                null,
                CancellationToken.None).ConfigureAwait(false);
            if (!waiting.Items.Any())
            {
                return;
            }

            await jobManager.ExecuteAsync(
                new JobEnqueueRequest
                {
                    JobType = MagpieJobs.Types.RootFolderContentImportResume,
                    Parameters = new Dictionary<string, string>
                    {
                        [MagpieJobs.Parameters.ContentHierarchyItemId] = itemId.ToString("D")
                    }
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "The metadata refresh of item {ContentHierarchyItemId} failed to hand over its waiting imports",
                itemId);
        }
    }

    private async Task RefreshAsync(
        Guid contentHierarchyItemId,
        Guid? userId,
        Guid? correlationId,
        IProgressReporter progress,
        bool operatorRequested = false,
        CancellationToken cancellationToken = default)
    {
        using var activity = ContentTelemetry.Source.StartActivity("magpie.metadata.refresh");
        activity?.SetTag("magpie.content_hierarchy_item_id", contentHierarchyItemId.ToString());
        var started = Stopwatch.GetTimestamp();
        string? refreshedContentType = null;

        try
        {
            refreshedContentType = await RefreshCoreAsync(
                contentHierarchyItemId,
                userId,
                correlationId,
                progress,
                operatorRequested,
                activity,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ContentTelemetry.RefreshDuration.Record(
                Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                new KeyValuePair<string, object?>(
                    "content_type",
                    refreshedContentType ?? activity?.GetTagItem("magpie.content_type") as string ?? "unknown"));
        }
    }

    private async Task<string?> RefreshCoreAsync(
        Guid contentHierarchyItemId,
        Guid? userId,
        Guid? correlationId,
        IProgressReporter progress,
        bool operatorRequested,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        progress.Report(0, "The refresh will load the content item.");

        var item = await contentHierarchyItemRepository.GetByIdAsync(contentHierarchyItemId, cancellationToken)
            .ConfigureAwait(false);
        if (item is null)
        {
            logger.LogInformation("The refresh skipped missing item {ContentHierarchyItemId}", contentHierarchyItemId);
            progress.Report(1, "The refresh stopped because the content item does not exist.");
            return null;
        }

        activity?.SetTag("magpie.content_type", item.ContentType);

        var container = item.MetadataContainer ??
            await metadataContainerRepository.GetByIdAsync(item.MetadataContainerId, cancellationToken)
                .ConfigureAwait(false);
        if (container is null)
        {
            logger.LogInformation(
                "The refresh skipped item {ContentHierarchyItemId} because it has no metadata container",
                item.Id);
            progress.Report(1, "The refresh stopped because the metadata container does not exist.");
            return item.ContentType;
        }

        if (contentTypeRegistry.GetDefinitionFor(item.ContentType) is null)
        {
            logger.LogWarning(
                "The refresh skipped item {ContentHierarchyItemId} because its content type is not registered",
                item.Id);
            progress.Report(1, "The refresh stopped because the content type is not registered.");
            return item.ContentType;
        }

        var providers = metadataProviders
            .Where(p => p.SupportedContentTypes.Any(supported => supported == "*" || supported == item.ContentType))
            .ToArray();
        activity?.SetTag("magpie.providers_matched", providers.Length);

        foreach (var group in providers
            .Where(p => !string.IsNullOrWhiteSpace(p.ProviderType))
            .GroupBy(p => p.ProviderType))
        {
            var members = group.ToList();
            if (members.Count <= 1)
            {
                continue;
            }

            var typeNames = string.Join(", ", members.Select(p => p.GetType().FullName));
            logger.LogWarning(
                "Two or more types use ProviderType {ProviderType}: {TypeNames}, so their contributions " +
                "will overwrite each other",
                group.Key,
                typeNames);
        }

        var existingContributions = container.Contributions
            .OrderBy(c => c.Ordinal)
            .ThenBy(c => c.ProviderType, StringComparer.Ordinal)
            .ToList();
        var (ancestorLanguagePreferences, ancestorMetadata) =
            await WalkAncestorsAsync(item, cancellationToken).ConfigureAwait(false);

        progress.Report(0, "The refresh will get metadata from the providers.");

        var providerTasks = new List<Task<ProviderFetchResult>>(providers.Length);
        foreach (var provider in providers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            providerTasks.Add(InvokeProviderAsync(
                provider,
                item,
                existingContributions,
                ancestorLanguagePreferences,
                ancestorMetadata,
                logger,
                cancellationToken));
        }

        var fetchResults = await Task.WhenAll(providerTasks).ConfigureAwait(false);
        var fetchByProvider = fetchResults.ToDictionary(r => r.Provider);

        var replacements = new List<ContributionReplacement>();
        var childDefinitions = new List<ProviderChildDefinition>();
        var expandChildren = operatorRequested ||
            item.EffectiveMonitoring != MonitoringMode.Unmonitored ||
            !item.Settings.ContainsKey(ContentHierarchyItemSettingsKeys.AddedAsParent);
        var completedProviders = 0;
        foreach (var provider in providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Report(
                providers.Length == 0 ? 0.5 : Math.Min(0.95, completedProviders / (double)providers.Length),
                $"The refresh will merge metadata from provider {provider.ProviderType}.");

            var fetch = fetchByProvider[provider];
            if (fetch.Exception is not null)
            {
                logger.LogWarning(fetch.Exception, "Metadata provider {ProviderType} failed", provider.ProviderType);
                completedProviders++;
                continue;
            }

            if (expandChildren && fetch.Result?.Children is { Count: > 0 } children)
            {
                childDefinitions.AddRange(children.Select(child => new ProviderChildDefinition(
                    provider.ProviderType,
                    child)));
            }

            var contribution = fetch.Result?.Contribution;
            if (contribution is not null)
            {
                var providerContributions = existingContributions
                    .Where(c => c.ProviderType == provider.ProviderType)
                    .ToArray();
                var ordinal = providerContributions.Length > 0
                    ? providerContributions.Min(c => c.Ordinal)
                    : (existingContributions.Count == 0 ? 0 : existingContributions.Max(c => c.Ordinal) + 1);

                contribution.ProviderType = string.IsNullOrWhiteSpace(contribution.ProviderType)
                    ? provider.ProviderType
                    : contribution.ProviderType;
                contribution.MetadataContainerId = container.Id;
                contribution.Ordinal = ordinal;
                contribution.DateLastRefreshed = timeProvider.GetUtcNow().UtcDateTime;

                var subjectRelationships = new List<SubjectRelationshipDefinition>();
                if (provider is IContentHierarchyMetadataRelationshipProvider relationshipProvider)
                {
                    using var expandActivity =
                        ContentTelemetry.Source.StartActivity("magpie.metadata.relationships.expand");
                    expandActivity?.SetTag("magpie.provider.type", provider.ProviderType);

                    try
                    {
                        var expanded = await relationshipProvider.GetRelationshipsAsync(
                            new MetadataRelationshipRequest
                            {
                                Item = item,
                                Contribution = contribution,
                                ExistingMetadata = existingContributions,
                                AncestorMetadata = ancestorMetadata,
                            },
                            cancellationToken).ConfigureAwait(false);
                        if (expanded is { Count: > 0 })
                        {
                            subjectRelationships.AddRange(expanded);
                        }

                        expandActivity?.SetTag("magpie.relationships.found_count", expanded?.Count ?? 0);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        expandActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                        expandActivity?.AddException(ex);
                        expandActivity?.SetTag("error.type", ex.GetType().FullName);
                        logger.LogError(
                            ex,
                            "Provider {ProviderType} failed to expand the related subjects, so the " +
                            "refresh saved no related subjects from this provider",
                            provider.ProviderType);
                    }
                }

                replacements.Add(new(providerContributions, contribution, subjectRelationships));

                existingContributions.RemoveAll(c => providerContributions.Any(p => p.Id == c.Id));
                existingContributions.Add(contribution);
                existingContributions = [.. existingContributions
                    .OrderBy(c => c.Ordinal)
                    .ThenBy(c => c.ProviderType, StringComparer.Ordinal)];
            }

            completedProviders++;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var resolvedTitle = ResolveCanonicalTitle(existingContributions);
        var resolvedYear = existingContributions
            .OrderBy(c => c.Ordinal)
            .Select(c => c.PublishDate?.Year)
            .FirstOrDefault(year => year is not null);

        var anyProviderFailed = fetchResults.Any(result => result.Exception is not null);
        var childDefinitionsAreComplete = childDefinitions.Count > 0 && !anyProviderFailed;
        var stillPlaceholder = string.IsNullOrWhiteSpace(resolvedTitle) &&
            item.PendingMetadataRefresh &&
            !childDefinitionsAreComplete;
        var onlyFailuresReturned = anyProviderFailed && replacements.Count == 0 && childDefinitions.Count == 0;
        if (stillPlaceholder || onlyFailuresReturned)
        {
            if (providers.Length == 0)
            {
                logger.LogInformation(
                    "No metadata provider handles the content type of item {ContentHierarchyItemId}",
                    item.Id);
                progress.Report(1, NoProviderMatchedStatus);
                return item.ContentType;
            }

            if (!operatorRequested && item.PendingMetadataRefresh)
            {
                await contentHierarchyItemRepository
                    .PatchAsync(
                        new ContentHierarchyItemPatch
                        {
                            Id = item.Id,
                            DateLastRefreshed = new() { Value = timeProvider.GetUtcNow().UtcDateTime }
                        },
                        userId,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (anyProviderFailed)
            {
                logger.LogWarning(
                    "A metadata provider failed for item {ContentHierarchyItemId} and the refresh will retry",
                    item.Id);
                progress.Report(1, ProviderFailedStatus);
                throw new MetadataNotReturnedException(ProviderFailedStatus);
            }

            logger.LogInformation("No provider returned metadata for item {ContentHierarchyItemId}", item.Id);
            progress.Report(1, NoMetadataReturnedStatus);
            return item.ContentType;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var addedRelationshipContainerIds = await ApplyRefreshWritesAsync(
            container.Id,
            replacements,
            childDefinitions,
            item,
            resolvedTitle,
            resolvedYear,
            userId,
            correlationId,
            cancellationToken).ConfigureAwait(false);

        try
        {
            await eventBus
                .PublishAsync(
                    ContentEventBuilder.BuildMetadataRefreshedEvent(new()
                    {
                        HierarchyItemId = item.Id,
                        MetadataContainerId = container.Id,
                        ParentId = item.ParentId,
                        ContentType = item.ContentType,
                        Level = item.Level,
                        TopLevel = item.ParentId is null,
                        RootFolderId = item.RootFolderId,
                        QualityTierListId = item.QualityTierListId,
                        Monitoring = item.EffectiveMonitoring != MonitoringMode.Unmonitored,
                        MetadataSourceContainerId = container.Id,
                        MetadataAddedContainerIds = addedRelationshipContainerIds
                    }) with
                    {
                        CorrelationId = correlationId
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "The refresh finished but failed to publish metadata.refreshed for item {ContentHierarchyItemId}",
                item.Id);
        }

        progress.Report(1, "The metadata refresh completed.");

        return item.ContentType;
    }

    private async Task<IReadOnlyList<Guid>> ApplyRefreshWritesAsync(
        Guid containerId,
        IReadOnlyList<ContributionReplacement> replacements,
        IReadOnlyList<ProviderChildDefinition> childDefinitions,
        ContentHierarchyItem item,
        string? resolvedTitle,
        int? resolvedYear,
        Guid? userId,
        Guid? correlationId,
        CancellationToken cancellationToken)
    {
        var addedRelationshipContainerIds = new List<Guid>();
        using var activity = ContentTelemetry.Source.StartActivity("magpie.metadata.write");
        activity?.SetTag("magpie.write.contributions_replaced", replacements.Count);

        var cascadedChildCount = 0;

        try
        {
            await transactionManager.ExecuteWithTransactionAsync(
                async ct =>
                {
                    var lineage = await contentHierarchyItemRepository.GetLineageAsync(item.Id, ct)
                        .ConfigureAwait(false);
                    await contentHierarchyItemRepository.LockAsync(lineage.LastOrDefault()?.Id ?? item.Id, ct)
                        .ConfigureAwait(false);
                    addedRelationshipContainerIds.Clear();
                    var resolvedSubjects = new List<ResolvedSubject>();
                    foreach (var replacement in replacements)
                    {
                        if (replacement.ExistingProviderContributions.Count == 1)
                        {
                            var existingId = replacement.ExistingProviderContributions[0].Id;
                            var updated = await metadataContainerRepository.UpdateContributionAsync(
                                containerId,
                                existingId,
                                replacement.Contribution,
                                userId,
                                ct).ConfigureAwait(false);
                            replacement.Contribution.Id = updated.Id;
                        }
                        else
                        {
                            if (replacement.ExistingProviderContributions.Count > 1)
                            {
                                var existingIds = replacement.ExistingProviderContributions.Select(c => c.Id).ToArray();
                                var primaryImageUrls = await metadataContainerRepository
                                    .ListPrimaryImageUrlsAsync(existingIds, ct)
                                    .ConfigureAwait(false);
                                var primaryImage = (
                                    from i in replacement.Contribution.Images
                                    where primaryImageUrls.Contains(i.Url)
                                    orderby i.Ordinal,
                                    i.Url.AbsoluteUri
                                    select i).FirstOrDefault();

                                foreach (var image in replacement.Contribution.Images)
                                {
                                    image.IsPrimary = ReferenceEquals(image, primaryImage);
                                }

                                await metadataContainerRepository.RemoveContributionsAsync(
                                    replacement.ExistingProviderContributions,
                                    userId,
                                    correlationId,
                                    ct).ConfigureAwait(false);
                            }

                            await metadataContainerRepository.AddContributionAsync(
                                containerId,
                                replacement.Contribution,
                                userId,
                                ct).ConfigureAwait(false);
                        }

                        if (replacement.SubjectRelationships.Count > 0)
                        {
                            addedRelationshipContainerIds.AddRange(await UpsertSubjectRelationshipsAsync(
                                replacement.Contribution,
                                replacement.SubjectRelationships,
                                resolvedSubjects,
                                userId,
                                correlationId,
                                ct).ConfigureAwait(false));
                        }
                    }

                    await MarkRefreshedAsync(
                        item,
                        resolvedTitle,
                        resolvedYear,
                        childDefinitions.Count > 0,
                        userId,
                        ct).ConfigureAwait(false);
                    var directChildren = await ListDirectChildrenAsync(item.Id, ct).ConfigureAwait(false);
                    var childIds = new HashSet<Guid>();
                    var recursedIds = new HashSet<Guid>();
                    if (childDefinitions.Count > 0)
                    {
                        await MaterializeDeclaredChildrenAsync(
                            item,
                            childDefinitions,
                            directChildren,
                            childIds,
                            recursedIds,
                            userId,
                            ct).ConfigureAwait(false);
                    }

                    childIds.UnionWith(directChildren
                        .Where(child => child.MetadataContainer?.Contributions.Any(
                            contribution => contribution.ExternalIds.Count > 0) == true)
                        .Select(child => child.Id));
                    childIds.ExceptWith(recursedIds);

                    using var cascadeActivity = ContentTelemetry.Source.StartActivity("magpie.metadata.cascade");
                    cascadeActivity?.SetTag("magpie.cascade.child_count", childIds.Count);
                    await EnqueueChildRefreshesAsync(childIds, userId, correlationId, ct).ConfigureAwait(false);
                    cascadedChildCount = childIds.Count;
                },
                cancellationToken).ConfigureAwait(false);

            ContentTelemetry.RefreshCascadeChildren.Record(
                cascadedChildCount,
                new KeyValuePair<string, object?>("content_type", item.ContentType));

            return addedRelationshipContainerIds;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            activity?.SetTag("error.type", ex.GetType().FullName);
            logger.LogError(ex, "The refresh failed to write the metadata for item {ContentHierarchyItemId}", item.Id);
            throw;
        }
    }

    private async Task MaterializeDeclaredChildrenAsync(
        ContentHierarchyItem parent,
        IReadOnlyList<ProviderChildDefinition> providerDefinitions,
        List<ContentHierarchyItem> existingChildren,
        ISet<Guid> refreshIds,
        ISet<Guid> recursedIds,
        Guid? userId,
        CancellationToken cancellationToken)
    {
        var childLevels = contentTypeRegistry.GetChildLevels(parent.ContentType, parent.Level)
            .Select(level => level.Slug)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var providerDefinition in providerDefinitions)
        {
            var providerType = providerDefinition.ProviderType;
            var definition = providerDefinition.Definition;
            cancellationToken.ThrowIfCancellationRequested();
            if (definition is null ||
                string.IsNullOrWhiteSpace(definition.Level) ||
                string.IsNullOrWhiteSpace(definition.Name) ||
                string.IsNullOrWhiteSpace(definition.Slug))
            {
                logger.LogWarning(
                    "The refresh skipped an invalid child definition from provider {ProviderType}",
                    providerType);
                continue;
            }

            if (!childLevels.Contains(definition.Level))
            {
                logger.LogWarning(
                    "The refresh skipped child level {ChildLevel} from provider {ProviderType} because it is not " +
                    "a valid child of {ParentLevel} for content type {ContentType}",
                    definition.Level,
                    providerType,
                    parent.Level,
                    parent.ContentType);
                continue;
            }

            var child = FindMatchingChild(definition, existingChildren);
            if (child is null)
            {
                var now = timeProvider.GetUtcNow().UtcDateTime;
                var metadataContainerId = Guid.NewGuid();
                child = new ContentHierarchyItem
                {
                    Id = Guid.NewGuid(),
                    MetadataContainerId = metadataContainerId,
                    MetadataContainer = new MetadataContainer { Id = metadataContainerId, CreatedAt = now },
                    ParentId = parent.Id,
                    ContentType = parent.ContentType,
                    Level = definition.Level,
                    Slug = definition.Slug,
                    Name = definition.Name,
                    Ordinal = definition.Ordinal,
                    AlignmentKey = definition.AlignmentKey,
                    PendingMetadataRefresh = true
                };
                InitializeContentPath(child, contentTypeRegistry);

                var created = await contentHierarchyItemRepository
                    .TryCreateAsync(child, userId, cancellationToken)
                    .ConfigureAwait(false);
                if (created)
                {
                    existingChildren.Add(child);
                }
                else
                {
                    existingChildren.Clear();
                    existingChildren.AddRange(await ListDirectChildrenAsync(parent.Id, cancellationToken)
                        .ConfigureAwait(false));
                    child = FindMatchingChild(definition, existingChildren) ??
                        throw new InvalidOperationException(
                            $"The hierarchy child {definition.Level}/{definition.Slug} could not be resolved.");
                }
            }

            await AddInitialChildContributionAsync(
                child,
                definition,
                providerType,
                userId,
                cancellationToken).ConfigureAwait(false);

            if (definition.Children.Count > 0)
            {
                recursedIds.Add(child.Id);
                var grandchildren = await ListDirectChildrenAsync(child.Id, cancellationToken)
                    .ConfigureAwait(false);
                await MaterializeDeclaredChildrenAsync(
                    child,
                    [.. definition.Children.Select(nested => new ProviderChildDefinition(providerType, nested))],
                    grandchildren,
                    refreshIds,
                    recursedIds,
                    userId,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                refreshIds.Add(child.Id);
            }
        }
    }

    private async Task AddInitialChildContributionAsync(
        ContentHierarchyItem child,
        ChildHierarchyDefinition definition,
        string providerType,
        Guid? userId,
        CancellationToken cancellationToken)
    {
        var externalIds = definition.ExternalIds
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value))
            .ToArray();
        var existingProviderContribution = child.MetadataContainer?.Contributions.FirstOrDefault(contribution =>
            string.Equals(contribution.ProviderType, providerType, StringComparison.Ordinal));
        if (existingProviderContribution is not null && externalIds.All(entry =>
            existingProviderContribution.ExternalIds.Any(externalId =>
                string.Equals(externalId.Source, entry.Key, StringComparison.Ordinal) &&
                string.Equals(externalId.Value, entry.Value, StringComparison.Ordinal))))
        {
            return;
        }

        var contribution = definition.InitialContribution;
        if (contribution is null && externalIds.Length == 0)
        {
            return;
        }

        contribution ??= new MetadataContribution { ProviderType = providerType };
        if (string.IsNullOrWhiteSpace(contribution.ProviderType))
        {
            contribution.ProviderType = providerType;
        }

        contribution.MetadataContainerId = child.MetadataContainerId;
        contribution.Ordinal = 0;
        contribution.DateLastRefreshed = timeProvider.GetUtcNow().UtcDateTime;
        foreach (var (source, value) in externalIds)
        {
            if (contribution.ExternalIds.Any(externalId =>
                string.Equals(externalId.Source, source, StringComparison.Ordinal) &&
                string.Equals(externalId.Value, value, StringComparison.Ordinal)))
            {
                continue;
            }

            contribution.ExternalIds.Add(new ExternalId
            {
                Source = source,
                Value = value,
                Ordinal = contribution.ExternalIds.Count
            });
        }

        var addedContribution = await metadataContainerRepository
            .AddContributionAsync(child.MetadataContainerId, contribution, userId, cancellationToken)
            .ConfigureAwait(false);
        child.MetadataContainer ??= new MetadataContainer { Id = child.MetadataContainerId };
        child.MetadataContainer.Contributions.Add(addedContribution);
    }

    private async Task<List<ContentHierarchyItem>> ListDirectChildrenAsync(
        Guid parentId,
        CancellationToken cancellationToken)
    {
        var children = await contentHierarchyItemRepository.QueryAllAsync(
            new ContentHierarchyItemCriteria
            {
                ParentId = new CriteriaSet<PropertyCriterion<Guid>>
                {
                    And = [new() { Operator = CriteriaValueOperator.Equals, Value = parentId }]
                }
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return [.. children];
    }

    private async Task<IReadOnlyList<Guid>> UpsertSubjectRelationshipsAsync(
        MetadataContribution contribution,
        IReadOnlyList<SubjectRelationshipDefinition> definitions,
        List<ResolvedSubject> resolvedSubjects,
        Guid? userId,
        Guid? correlationId,
        CancellationToken cancellationToken)
    {
        var seen = await metadataContainerRepository
            .ListRelationshipKeysAsync(contribution.Id, cancellationToken)
            .ConfigureAwait(false);

        var seenSet = seen.ToHashSet();
        var addedContainerIds = new List<Guid>();
        var warnedUnsupportedFallbackKinds = new HashSet<string>(StringComparer.Ordinal);
        var storedSubjects = await FindExistingSubjectCandidatesAsync(definitions, cancellationToken)
            .ConfigureAwait(false);

        foreach (var definition in definitions)
        {
            if (definition is null ||
                string.IsNullOrWhiteSpace(definition.RelationshipKind) ||
                string.IsNullOrWhiteSpace(definition.SubjectKind) ||
                string.IsNullOrWhiteSpace(definition.SubjectName))
            {
                continue;
            }

            var subjectKind = subjectKindRegistry.Definitions
                .FirstOrDefault(kind => string.Equals(kind.Slug, definition.SubjectKind, StringComparison.Ordinal));
            if (subjectKind is null)
            {
                logger.LogWarning("The refresh skipped unknown subject kind {SubjectKind}", definition.SubjectKind);
                continue;
            }

            var fallbackFields = subjectKind.FallbackIdentityFields;
            var unsupportedFields = GetUnsupportedFallbackIdentityFields(fallbackFields);
            if (unsupportedFields != MetadataField.None &&
                warnedUnsupportedFallbackKinds.Add(definition.SubjectKind))
            {
                logger.LogWarning(
                    "Subject kind {SubjectKind} declares unsupported fallback identity fields " +
                    "{FallbackIdentityFields}; fallback matching is disabled",
                    definition.SubjectKind,
                    unsupportedFields);
            }

            var externalIds = GetExternalIds(definition);
            if (HasExternalIdConflict(externalIds, externalIds))
            {
                logger.LogWarning(
                    "The metadata refresh found conflicting incoming identifiers for subject {SubjectName} " +
                    "of kind {SubjectKind}; the association remains unresolved",
                    definition.SubjectName,
                    definition.SubjectKind);
                continue;
            }

            var storedCandidates = storedSubjects.Where(subject =>
                string.Equals(subject.Definition.SubjectKind, definition.SubjectKind, StringComparison.Ordinal) &&
                externalIds.Any(subject.ExternalIds.Contains)).ToArray();
            var candidates = resolvedSubjects.Concat(storedCandidates)
                .Where(subject => string.Equals(
                    subject.Definition.SubjectKind,
                    definition.SubjectKind,
                    StringComparison.Ordinal))
                .GroupBy(subject => subject.MetadataContainerId)
                .Select(group => new
                {
                    ContainerId = group.Key,
                    ExternalIds = group.SelectMany(subject => subject.ExternalIds).Distinct().ToArray(),
                    MatchesFallback = group.Any(subject =>
                        MatchesResolvedSubjectFallbackIdentity(definition, subject, fallbackFields))
                })
                .ToArray();
            var externalMatches = candidates
                .Where(candidate => externalIds.Any(candidate.ExternalIds.Contains))
                .ToArray();
            var compatible = (externalMatches.Length > 0
                    ? externalMatches
                    : candidates.Where(candidate => candidate.MatchesFallback))
                .Where(candidate => !HasExternalIdConflict(externalIds, candidate.ExternalIds))
                .ToArray();
            if (compatible.Length > 1 || externalMatches.Length > 0 && compatible.Length == 0)
            {
                logger.LogWarning(
                    "The metadata refresh found ambiguous or conflicting identity matches for subject " +
                    "{SubjectName} of kind {SubjectKind}; the association remains unresolved",
                    definition.SubjectName,
                    definition.SubjectKind);
                continue;
            }

            Guid? subjectContainerId = compatible.Length == 1 ? compatible[0].ContainerId : null;
            if (subjectContainerId is null)
            {
                subjectContainerId = await UpsertSubjectAsync(definition, userId, correlationId, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (subjectContainerId is null)
            {
                continue;
            }

            resolvedSubjects.AddRange(storedCandidates.Where(subject =>
                subject.MetadataContainerId == subjectContainerId.Value));
            resolvedSubjects.Add(new(definition, subjectContainerId.Value, externalIds));

            var key = new MetadataRelationshipKey(
                subjectContainerId,
                definition.RelationshipKind,
                definition.RelationshipQualifier);

            if (!seenSet.Add(key))
            {
                continue;
            }

            await metadataContainerRepository.AddRelationshipAsync(
                new Relationship
                {
                    Id = Guid.NewGuid(),
                    MetadataContributionId = contribution.Id,
                    RelatedMetadataContainerId = subjectContainerId,
                    Kind = definition.RelationshipKind,
                    Qualifier = definition.RelationshipQualifier,
                    Ordinal = definition.RelationshipOrdinal
                },
                cancellationToken).ConfigureAwait(false);
            addedContainerIds.Add(subjectContainerId.Value);
        }

        return addedContainerIds;
    }

    private async Task<Guid?> UpsertSubjectAsync(
        SubjectRelationshipDefinition definition,
        Guid? userId,
        Guid? correlationId,
        CancellationToken cancellationToken)
    {
        var containerId = Guid.NewGuid();
        var subject = new Subject
        {
            Id = NewSubjectId(definition),
            Kind = definition.SubjectKind,
            MetadataContainerId = containerId,
            MetadataContainer = new() { Id = containerId }
        };
        if (!await subjectRepository.TryCreateAsync(subject, userId, cancellationToken).ConfigureAwait(false))
        {
            var existing = await subjectRepository.ListIdentityDetailsAsync([subject.Id], cancellationToken)
                .ConfigureAwait(false);
            return existing.FirstOrDefault()?.MetadataContainerId;
        }

        if (definition.InitialSubjectContribution is not null)
        {
            var seedContribution = definition.InitialSubjectContribution;
            seedContribution.MetadataContainerId = subject.MetadataContainerId;
            seedContribution.DateLastRefreshed = timeProvider.GetUtcNow().UtcDateTime;
            await metadataContainerRepository
                .AddContributionAsync(subject.MetadataContainerId, seedContribution, userId, cancellationToken)
                .ConfigureAwait(false);
        }

        var hasExternalId = definition.SubjectExternalIds is { Count: > 0 } &&
            definition.SubjectExternalIds.Any(kvp =>
                !string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value));
        if (hasExternalId)
        {
            await jobManager.ExecuteAsync(
                new JobEnqueueRequest
                {
                    JobType = MagpieJobs.Types.SubjectMetadataRefreshItem,
                    Parameters = new Dictionary<string, string>()
                    {
                        [MagpieJobs.Parameters.SubjectId] = subject.Id.ToString("D"),
                    },
                    CorrelationId = correlationId,
                    UserId = userId,
                    Mode = JobExecutionMode.Queue,
                },
                cancellationToken).ConfigureAwait(false);

            logger.LogDebug(
                "The metadata refresh enqueued a refresh for subject {SubjectId} of kind {Kind}",
                subject.Id,
                subject.Kind);
        }

        return subject.MetadataContainerId;
    }

    private async Task<IReadOnlyList<ResolvedSubject>> FindExistingSubjectCandidatesAsync(
        IReadOnlyList<SubjectRelationshipDefinition> definitions,
        CancellationToken cancellationToken)
    {
        var candidates = new List<ResolvedSubject>();
        foreach (var group in definitions.Where(definition => definition is not null &&
            !string.IsNullOrWhiteSpace(definition.SubjectKind))
            .GroupBy(definition => definition.SubjectKind, StringComparer.Ordinal))
        {
            var externalIds = group.SelectMany(GetIncomingExternalIds).Distinct()
                .Select(pair => new ExternalId { Source = pair.Key, Value = pair.Value }).ToArray();
            if (externalIds.Length == 0)
            {
                continue;
            }

            var subjectIds = await subjectRepository.ListIdsByExternalIdentityAsync(
                group.Key,
                externalIds,
                cancellationToken).ConfigureAwait(false);
            var subjects = await subjectRepository.ListIdentityDetailsAsync(subjectIds, cancellationToken)
                .ConfigureAwait(false);
            foreach (var subject in subjects)
            {
                if (subject.MetadataContainer is null ||
                    !string.Equals(subject.Kind, group.Key, StringComparison.Ordinal))
                {
                    continue;
                }

                var storedIds = GetExternalIds(subject.MetadataContainer.Contributions.SelectMany(c => c.ExternalIds));
                foreach (var contribution in subject.MetadataContainer.Contributions)
                {
                    candidates.Add(new(
                        group.First() with { InitialSubjectContribution = contribution },
                        subject.MetadataContainerId,
                        storedIds));
                }
            }
        }

        return candidates;
    }

    private async Task EnqueueChildRefreshesAsync(
        IReadOnlyCollection<Guid> childIds,
        Guid? userId,
        Guid? correlationId,
        CancellationToken cancellationToken)
    {
        foreach (var childId in childIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await jobManager.ExecuteAsync(
                new JobEnqueueRequest
                {
                    JobType = Spec.JobType,
                    Parameters = new Dictionary<string, string>
                    {
                        [MagpieJobs.Parameters.ContentHierarchyItemId] = childId.ToString("D")
                    },
                    CorrelationId = correlationId,
                    UserId = userId,
                    Mode = JobExecutionMode.Queue,
                },
                cancellationToken).ConfigureAwait(false);
        }

        if (childIds.Count > 0)
        {
            logger.LogInformation("The refresh enqueued {ChildCount} direct children", childIds.Count);
        }
    }

    private async Task MarkRefreshedAsync(
        ContentHierarchyItem item,
        string? resolvedTitle,
        int? resolvedYear,
        bool hasDeclaredChildren,
        Guid? userId,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var current = await contentHierarchyItemRepository.GetByIdAsync(item.Id, cancellationToken)
            .ConfigureAwait(false) ?? item;

        var shouldWriteName = !string.IsNullOrWhiteSpace(resolvedTitle) &&
            (string.IsNullOrWhiteSpace(current.Name) || current.PendingMetadataRefresh);
        var origin = current.Settings.TryGetValue(PathOriginSetting, out var pathOrigin) ? pathOrigin : null;
        var isAbsolute = current.Path is not null && Path.IsPathFullyQualified(
            current.Path.Trim().Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));
        var shouldReplacePlaceholderPath = shouldWriteName &&
            current.PendingMetadataRefresh &&
            string.Equals(origin, GeneratedPathOrigin, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(current.Path, current.Slug.NormalizeContentPathSegment(), StringComparison.Ordinal) &&
            !isAbsolute &&
            current.ContentItem is not { MediaFiles.Count: > 0 };
        var name = shouldWriteName ? resolvedTitle! : null;
        string? path = null;
        if (shouldReplacePlaceholderPath)
        {
            var level = contentTypeRegistry.GetDefinitionFor(current.ContentType)?.LevelDefinitions
                .FirstOrDefault(definition => definition.Slug == current.Level);
            if (level?.Subfolder is not null)
            {
                path = (name ?? current.Name).ToGeneratedContentPath(resolvedYear);
            }
        }

        var clearAddedAsParent = hasDeclaredChildren &&
            current.EffectiveMonitoring != MonitoringMode.Unmonitored &&
            current.Settings.ContainsKey(ContentHierarchyItemSettingsKeys.AddedAsParent);
        await contentHierarchyItemRepository
            .PatchAsync(
                new ContentHierarchyItemPatch
                {
                    Id = current.Id,
                    Name = name is null ? null : new() { Value = name },
                    Path = path is null ? null : new() { Value = path },
                    Settings = path is null && !clearAddedAsParent
                        ? null
                        : new()
                        {
                            Add = path is null
                                ? null
                                : new Dictionary<string, string> { [PathOriginSetting] = GeneratedPathOrigin },
                            Remove = clearAddedAsParent ? [ContentHierarchyItemSettingsKeys.AddedAsParent] : null
                        },
                    PendingMetadataRefresh = new() { Value = false },
                    DateLastRefreshed = new() { Value = now }
                },
                userId,
                cancellationToken)
            .ConfigureAwait(false);
        await metadataContainerRepository
            .PatchAsync(
                new MetadataContainerPatch
                {
                    ContainerId = current.MetadataContainerId,
                    DateLastRefreshed = new() { Value = now }
                },
                userId,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<(IReadOnlyList<string>? LanguagePreferences, IReadOnlyList<MetadataContribution> Metadata)>
        WalkAncestorsAsync(ContentHierarchyItem item, CancellationToken cancellationToken)
    {
        IReadOnlyList<string>? languagePreferences = null;
        var metadata = new List<MetadataContribution>();

        var visited = new HashSet<Guid> { item.Id };

        var parentId = item.ParentId;
        while (parentId is not null && visited.Add(parentId.Value))
        {
            var parent = await contentHierarchyItemRepository.GetByIdAsync(parentId.Value, cancellationToken)
                .ConfigureAwait(false);
            if (parent is null)
            {
                break;
            }

            if (languagePreferences is null && parent.LanguagePreferences.Count > 0)
            {
                languagePreferences = parent.LanguagePreferences;
            }

            var container = parent.MetadataContainer ??
                await metadataContainerRepository.GetByIdAsync(parent.MetadataContainerId, cancellationToken)
                    .ConfigureAwait(false);
            if (container is not null)
            {
                metadata.AddRange(container.Contributions.OrderBy(c => c.Ordinal));
            }

            parentId = parent.ParentId;
        }

        return (languagePreferences, metadata);
    }
}
