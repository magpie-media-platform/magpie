import { useCallback } from 'react';

import { selectProviderChoices, useProviderCatalog, type ProviderDescriptor } from '@/hooks/useProviderCatalog';

interface ProviderTypesResult {
    types: string[];
    labels: Record<string, string>;
    isLoading: boolean;
    isError: boolean;
}

function useIntegrationProviderTypes(kind: string, enabled = true): ProviderTypesResult {
    const select = useCallback((providers: ProviderDescriptor[]) => selectProviderChoices(providers, kind), [kind]);
    const query = useProviderCatalog(select, enabled);
    return {
        types: query.data?.types ?? [],
        labels: query.data?.labels ?? {},
        isLoading: query.isLoading,
        isError: query.isError,
    };
}

export function useDownloadClientProviderTypes(): ProviderTypesResult {
    return useIntegrationProviderTypes('downloadClient');
}

export function useMediaServerProviderTypes(): ProviderTypesResult {
    return useIntegrationProviderTypes('mediaServer');
}

export function useIndexerProviderTypes(enabled = true): ProviderTypesResult {
    return useIntegrationProviderTypes('indexer', enabled);
}

export function useIndexerFeedProviderTypes(): ProviderTypesResult {
    return useIntegrationProviderTypes('indexerFeed');
}
