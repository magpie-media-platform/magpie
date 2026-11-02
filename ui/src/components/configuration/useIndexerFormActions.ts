import { useCallback, useEffect } from 'react';

import { useToast } from '@/components/ui/Toast';
import { useInstanceName } from '@/hooks/useInstanceName';
import { useTestIndexerSettings, type IntegrationSettingsTestRequest } from '@/hooks/useTestConnection';
import { isAbortError } from '@/lib/api';
import { getErrorMessage } from '@/lib/errors';

import type { IndexerFormValues } from './IndexerForm';

export function useIndexerFormTest(open: boolean, title = 'Indexer') {
    const { toast } = useToast();
    const { mutate, isPending, cancel } = useTestIndexerSettings();

    useEffect(() => {
        if (open) {
            return cancel;
        }
    }, [open, cancel]);

    const test = useCallback(
        (request: IntegrationSettingsTestRequest) => {
            mutate(request, {
                onSuccess: (result) => {
                    toast({ title, description: result.message, variant: result.success ? 'success' : 'error' });
                },
                onError: (error) => {
                    if (!isAbortError(error)) {
                        toast({
                            title,
                            description: getErrorMessage(error, 'Failed to test connection'),
                            variant: 'error',
                        });
                    }
                },
            });
        },
        [mutate, title, toast],
    );

    return { test, isTesting: isPending };
}

export function useIndexerFormSubmit(
    createIndexer: (values: IndexerFormValues) => Promise<unknown>,
    onCreated: () => void,
) {
    const { toast } = useToast();
    const instanceName = useInstanceName();

    return useCallback(
        async (values: IndexerFormValues) => {
            try {
                await createIndexer(values);
            } catch (error) {
                toast({
                    title: 'Failed to create indexer',
                    description: getErrorMessage(error, 'Check the indexer settings and try again.'),
                    variant: 'error',
                });
                throw error;
            }
            toast({
                title: 'Indexer created',
                description: `${instanceName} created ${values.name}.`,
                variant: 'success',
            });
            onCreated();
        },
        [createIndexer, instanceName, onCreated, toast],
    );
}
