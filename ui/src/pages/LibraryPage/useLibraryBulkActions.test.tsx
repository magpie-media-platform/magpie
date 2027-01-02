import { describe, it, expect, vi, beforeEach } from 'vitest';
import { act, renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';

import { useBulkSelection } from '@/hooks/useBulkSelection';
import { ApiError } from '@/lib/api';
import * as api from '@/lib/api';

import { useLibraryBulkActions } from './useLibraryBulkActions';

const mockToast = vi.fn();
const mockUseQualityTierLists = vi.fn();

vi.mock('@/lib/api', async (importOriginal) => {
    const actual = await importOriginal<typeof import('@/lib/api')>();
    return {
        ...actual,
        apiGet: vi.fn(),
        apiPost: vi.fn(),
        apiPatch: vi.fn(),
    };
});

vi.mock('@/components/ui/Toast', async (importOriginal) => {
    const actual = await importOriginal<typeof import('@/components/ui/Toast')>();
    return { ...actual, useToast: () => ({ toast: mockToast }) };
});

vi.mock('@/hooks/useEventStream', () => ({
    useEventStream: vi.fn(),
}));

vi.mock('@/hooks/useRootFolders', () => ({
    useRootFolders: () => ({
        folders: [
            { id: 'root-1', contentType: 'kind-x', name: 'Movies', path: '/movies' },
            { id: 'root-2', contentType: 'kind-y', name: 'Music', path: '/music' },
        ],
    }),
}));

vi.mock('@/hooks/useQualityTierLists', () => ({
    useQualityTierLists: (options: unknown) => mockUseQualityTierLists(options),
}));

const SCOPE_FILTER = {
    filter: 'ParentId null and ContentType = "kind-x" and Level = "kind-x-scene" and (Relationships !has (Kind = "director"))',
    topLevelOnly: true,
};

function createWrapper(queryClient: QueryClient) {
    return function Wrapper({ children }: { children: ReactNode }) {
        return <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>;
    };
}

function renderBulkActions(bulkFilter = SCOPE_FILTER) {
    const queryClient = new QueryClient({
        defaultOptions: { queries: { retry: false, gcTime: 0, staleTime: 0 } },
    });

    return renderHook(
        () => {
            const selection = useBulkSelection({ pageRowIds: ['content-1', 'content-2'], totalCount: 250 });
            const actions = useLibraryBulkActions({
                selection,
                bulkFilter,
                selectedContentType: 'kind-x',
                routeContentType: bulkFilter === SCOPE_FILTER ? 'kind-x' : undefined,
            });
            return { selection, actions };
        },
        { wrapper: createWrapper(queryClient) },
    );
}

describe('useLibraryBulkActions', () => {
    beforeEach(() => {
        vi.clearAllMocks();
        vi.mocked(api.apiGet).mockResolvedValue([]);
        vi.mocked(api.apiPatch).mockResolvedValue({ count: 1, error: null });
        vi.mocked(api.apiPost).mockResolvedValue({ count: 1, error: null });
        mockUseQualityTierLists.mockReturnValue({ tierLists: [] });
    });

    it('offers every tier list with its MIME scope in the label', () => {
        mockUseQualityTierLists.mockReturnValue({
            tierLists: [
                { id: 'video', name: 'Video', mimeTypes: ['video/*'] },
                { id: 'universal', name: 'Universal', mimeTypes: [] },
            ],
        });

        const { result } = renderBulkActions();

        expect(result.current.actions.qualityTierListOptions).toEqual([
            { id: 'video', label: 'Video - video/*' },
            { id: 'universal', label: 'Universal - Any MIME type' },
        ]);
    });

    describe('explicit ids', () => {
        it('does nothing when no row is selected', async () => {
            const { result } = renderBulkActions();

            await act(async () => {
                await result.current.actions.handleBulkSetMonitoring(true);
            });

            expect(api.apiPatch).not.toHaveBeenCalled();
        });

        it('PATCHes the consolidated bulk route to monitor the selected ids', async () => {
            const { result } = renderBulkActions();

            act(() => result.current.selection.toggleRow('content-1', true));
            await act(async () => {
                await result.current.actions.handleBulkSetMonitoring(true);
            });

            expect(api.apiPatch).toHaveBeenCalledWith('/content/bulk', {
                ids: ['content-1'],
                patch: { monitoring: { value: 'Monitored' } },
            });
        });

        it('PATCHes the consolidated bulk route to unmonitor the selected ids', async () => {
            const { result } = renderBulkActions();

            act(() => result.current.selection.toggleRow('content-1', true));
            act(() => result.current.selection.toggleRow('content-2', true));
            await act(async () => {
                await result.current.actions.handleBulkSetMonitoring(false);
            });

            expect(api.apiPatch).toHaveBeenCalledWith('/content/bulk', {
                ids: ['content-1', 'content-2'],
                patch: { monitoring: { value: 'Unmonitored' } },
            });
        });

        it('PATCHes the consolidated bulk route to add and remove tags on the selected ids', async () => {
            const { result } = renderBulkActions();

            act(() => result.current.selection.toggleRow('content-1', true));
            await act(async () => {
                await result.current.actions.handleApplyTags({
                    tagsToAdd: ['Favorites'],
                    tagsToRemove: ['Archive'],
                });
            });

            expect(api.apiPatch).toHaveBeenCalledWith('/content/bulk', {
                ids: ['content-1'],
                patch: { tags: { add: ['Favorites'], remove: ['Archive'] } },
            });
        });

        it('PATCHes the consolidated bulk route to set the root folder on the selected ids', async () => {
            const { result } = renderBulkActions();

            act(() => result.current.selection.toggleRow('content-1', true));
            await act(async () => {
                await result.current.actions.handleApplyRootFolder('root-1');
            });

            expect(api.apiPatch).toHaveBeenCalledWith('/content/bulk', {
                ids: ['content-1'],
                patch: { rootFolderId: { value: 'root-1' } },
            });
        });

        it('PATCHes the consolidated bulk route to reset the quality tier list on the selected ids', async () => {
            const { result } = renderBulkActions();

            act(() => result.current.selection.toggleRow('content-1', true));
            await act(async () => {
                await result.current.actions.handleApplyQualityTierList(null);
            });

            expect(api.apiPatch).toHaveBeenCalledWith('/content/bulk', {
                ids: ['content-1'],
                patch: { qualityTierListId: { value: null } },
            });
        });

        it('POSTs the bulk delete route with the selected ids', async () => {
            const { result } = renderBulkActions();

            act(() => result.current.selection.toggleRow('content-1', true));
            await act(async () => {
                await result.current.actions.handleConfirmBulkDelete();
            });

            expect(api.apiPost).toHaveBeenCalledWith('/content/bulk/delete', {
                ids: ['content-1'],
                deleteFromLibrary: false,
            });
        });

        it('shows the deleted count and the kept items until dismissed when part of the bulk delete fails', async () => {
            const error = '3 items were kept because deletion failed: A; B; C.';
            vi.mocked(api.apiPost).mockResolvedValue({ count: 97, error });
            const { result } = renderBulkActions();

            act(() => result.current.selection.toggleRow('content-1', true));
            await act(async () => {
                await result.current.actions.handleConfirmBulkDelete();
            });

            expect(mockToast).toHaveBeenCalledWith({
                title: '97 items deleted',
                description: error,
                variant: 'warning',
                duration: Infinity,
            });
            expect(result.current.selection.resolve()).toMatchObject({ ids: [] });
        });
    });

    describe('select across pages', () => {
        it('sends the scope filter instead of ids when monitoring every matching item', async () => {
            const { result } = renderBulkActions();

            act(() => result.current.selection.selectAllAcrossPages());
            await act(async () => {
                await result.current.actions.handleBulkSetMonitoring(false);
            });

            expect(api.apiPatch).toHaveBeenCalledWith('/content/bulk', {
                ...SCOPE_FILTER,
                patch: { monitoring: { value: 'Unmonitored' } },
            });
        });

        it('sends the scope filter instead of ids when tagging every matching item', async () => {
            const { result } = renderBulkActions();

            act(() => result.current.selection.selectAllAcrossPages());
            await act(async () => {
                await result.current.actions.handleApplyTags({ tagsToAdd: ['Favorites'], tagsToRemove: [] });
            });

            expect(api.apiPatch).toHaveBeenCalledWith('/content/bulk', {
                ...SCOPE_FILTER,
                patch: { tags: { add: ['Favorites'] } },
            });
        });

        it('sends the scope filter instead of ids when setting the root folder on every matching item', async () => {
            const { result } = renderBulkActions();

            act(() => result.current.selection.selectAllAcrossPages());
            await act(async () => {
                await result.current.actions.handleApplyRootFolder('root-1');
            });

            expect(api.apiPatch).toHaveBeenCalledWith('/content/bulk', {
                ...SCOPE_FILTER,
                patch: { rootFolderId: { value: 'root-1' } },
            });
        });

        it.each([249, 250])('checks the entire filter when %i of 250 matches have the visible type', async (count) => {
            vi.mocked(api.apiGet).mockImplementation((path) =>
                Promise.resolve(path.startsWith('/content?') ? { totalItems: count, items: [] } : []),
            );
            const { result } = renderBulkActions({ filter: 'ParentId null', topLevelOnly: true });
            act(() => result.current.selection.selectAllAcrossPages());
            expect(api.apiGet).not.toHaveBeenCalledWith(expect.stringContaining('/content?'), expect.anything());

            act(() => result.current.actions.openBulkRootFolder());
            await waitFor(() =>
                expect(api.apiGet).toHaveBeenCalledWith(expect.stringContaining('/content?'), expect.anything()),
            );
            const url = new URL(
                vi.mocked(api.apiGet).mock.calls.find(([path]) => path.startsWith('/content?'))![0],
                'http://localhost',
            );
            expect(url.searchParams.get('filter')).toBe('ParentId null');
            expect(url.searchParams.get('topLevelOnly')).toBe('true');
            expect(url.searchParams.get('contentType')).toBe('kind-x');
            expect(url.searchParams.get('pageSize')).toBe('1');
            await waitFor(() => expect(result.current.actions.rootFolderHint).not.toContain('Checking'));
            expect(result.current.actions.rootFolderOptions.map((option) => option.id)).toEqual(
                count === 250 ? ['root-1'] : [],
            );
        });

        it('keeps inheritance available if checking the other pages fails', async () => {
            vi.mocked(api.apiGet).mockImplementation((path) =>
                path.startsWith('/content?') ? Promise.reject(new Error('Offline')) : Promise.resolve([]),
            );
            const { result } = renderBulkActions({ filter: 'ParentId null', topLevelOnly: true });
            act(() => result.current.selection.selectAllAcrossPages());
            act(() => result.current.actions.openBulkRootFolder());

            await waitFor(() => expect(result.current.actions.rootFolderHint).toContain('Could not check'));
            expect(result.current.actions.rootFolderOptions).toEqual([]);
            await act(async () => {
                await result.current.actions.handleApplyRootFolder(null);
            });
            expect(api.apiPatch).toHaveBeenCalledWith('/content/bulk', {
                filter: 'ParentId null',
                topLevelOnly: true,
                patch: { rootFolderId: { value: null } },
            });
        });

        it('sends the scope filter instead of ids when setting quality tiers on every matching item', async () => {
            const { result } = renderBulkActions();

            act(() => result.current.selection.selectAllAcrossPages());
            await act(async () => {
                await result.current.actions.handleApplyQualityTierList('tier-1');
            });

            expect(api.apiPatch).toHaveBeenCalledWith('/content/bulk', {
                ...SCOPE_FILTER,
                patch: { qualityTierListId: { value: 'tier-1' } },
            });
        });

        it('sends the scope filter instead of ids when deleting every matching item', async () => {
            const { result } = renderBulkActions();

            act(() => result.current.selection.selectAllAcrossPages());
            await act(async () => {
                await result.current.actions.handleConfirmBulkDelete();
            });

            expect(api.apiPost).toHaveBeenCalledWith('/content/bulk/delete', {
                ...SCOPE_FILTER,
                deleteFromLibrary: false,
            });
        });

        it('deletes files for every matching item when the file choice is on', async () => {
            const { result } = renderBulkActions();

            act(() => result.current.selection.selectAllAcrossPages());
            act(() => result.current.actions.setBulkDeleteFiles(true));
            await act(async () => {
                await result.current.actions.handleConfirmBulkDelete();
            });

            expect(api.apiPost).toHaveBeenCalledWith('/content/bulk/delete', {
                ...SCOPE_FILTER,
                deleteFromLibrary: true,
            });
        });

        it('previews the files of the selected ids once the dialog is open with the file choice on', async () => {
            vi.mocked(api.apiPost).mockResolvedValue([{ path: '/media/film.mkv', size: 3124000000, isShared: false }]);
            const { result } = renderBulkActions();

            act(() => result.current.selection.toggleRow('content-1', true));
            act(() => result.current.actions.openBulkDeleteConfirm());
            expect(api.apiPost).not.toHaveBeenCalled();
            act(() => result.current.actions.setBulkDeleteFiles(true));

            await waitFor(() => {
                expect(result.current.actions.bulkDeletePreview.data).toEqual([
                    { path: '/media/film.mkv', size: 3124000000, isShared: false },
                ]);
            });
            expect(api.apiPost).toHaveBeenCalledWith('/content/bulk/delete-preview', {
                ids: ['content-1'],
                deleteFromLibrary: true,
            });
        });

        it('does not fetch the preview again when the delete invalidates the content queries', async () => {
            vi.mocked(api.apiPost).mockImplementation((path) =>
                Promise.resolve(path === '/content/bulk/delete' ? { count: 1, error: null } : []),
            );
            const { result } = renderBulkActions();

            act(() => result.current.selection.toggleRow('content-1', true));
            act(() => result.current.actions.openBulkDeleteConfirm());
            act(() => result.current.actions.setBulkDeleteFiles(true));
            await waitFor(() => expect(result.current.actions.bulkDeletePreview.data).toEqual([]));
            await act(async () => {
                await result.current.actions.handleConfirmBulkDelete();
            });

            expect(api.apiPost).toHaveBeenCalledTimes(2);
        });

        it('previews the files of every matching item with the scope filter', async () => {
            vi.mocked(api.apiPost).mockResolvedValue([]);
            const { result } = renderBulkActions();

            act(() => result.current.selection.selectAllAcrossPages());
            act(() => result.current.actions.openBulkDeleteConfirm());
            act(() => result.current.actions.setBulkDeleteFiles(true));

            await waitFor(() => {
                expect(api.apiPost).toHaveBeenCalledWith('/content/bulk/delete-preview', {
                    ...SCOPE_FILTER,
                    deleteFromLibrary: true,
                });
            });
        });

        it('refuses to widen the target set when rows were deselected inside a select-all', async () => {
            const { result } = renderBulkActions();

            act(() => result.current.selection.selectAllAcrossPages());
            act(() => result.current.selection.toggleRow('content-2', false));
            await act(async () => {
                await result.current.actions.handleBulkSetMonitoring(false);
            });

            expect(api.apiPatch).not.toHaveBeenCalled();
            expect(mockToast).toHaveBeenCalledWith({
                title: 'Cannot apply to a partial select-all',
                description:
                    'Deselecting rows within a select-all is not supported. Clear the selection and pick rows directly.',
                variant: 'error',
            });
        });
    });

    describe('outcome handling', () => {
        it('reports the updated count and clears the selection on success', async () => {
            vi.mocked(api.apiPatch).mockResolvedValue({ count: 3, error: null });
            const { result } = renderBulkActions();

            act(() => result.current.selection.toggleRow('content-1', true));
            await act(async () => {
                await result.current.actions.handleBulkSetMonitoring(false);
            });

            expect(mockToast).toHaveBeenCalledWith({
                title: '3 items unmonitored',
                variant: 'success',
            });
            await waitFor(() => expect(result.current.selection.selectedIds).toEqual([]));
        });

        it('refreshes the content list after a bulk patch', async () => {
            const queryClient = new QueryClient({
                defaultOptions: { queries: { retry: false, gcTime: 0, staleTime: 0 } },
            });
            const invalidateQueries = vi.spyOn(queryClient, 'invalidateQueries');
            const { result } = renderHook(
                () => {
                    const selection = useBulkSelection({ pageRowIds: ['content-1'], totalCount: 1 });
                    const actions = useLibraryBulkActions({
                        selection,
                        bulkFilter: SCOPE_FILTER,
                        selectedContentType: 'kind-x',
                    });
                    return { selection, actions };
                },
                { wrapper: createWrapper(queryClient) },
            );

            act(() => result.current.selection.toggleRow('content-1', true));
            await act(async () => {
                await result.current.actions.handleBulkSetMonitoring(false);
            });

            await waitFor(() => expect(invalidateQueries).toHaveBeenCalledWith({ queryKey: ['content'] }));
        });

        it('surfaces the server error detail when the request fails', async () => {
            vi.mocked(api.apiPatch).mockRejectedValue(
                new ApiError(400, 'Unknown field Bogus at position 4', { message: 'Unknown field Bogus' }),
            );
            const { result } = renderBulkActions();

            act(() => result.current.selection.toggleRow('content-1', true));
            await act(async () => {
                await result.current.actions.handleBulkSetMonitoring(false);
            });

            expect(mockToast).toHaveBeenCalledWith({
                title: 'Failed to unmonitor items',
                description: 'Unknown field Bogus at position 4',
                variant: 'error',
            });
        });

        it('surfaces the server error carried on a successful response', async () => {
            vi.mocked(api.apiPatch).mockResolvedValue({ count: 0, error: 'Root folder is not writable' });
            const { result } = renderBulkActions();

            act(() => result.current.selection.toggleRow('content-1', true));
            await act(async () => {
                await result.current.actions.handleApplyRootFolder('root-1');
            });

            expect(mockToast).toHaveBeenCalledWith({
                title: 'Failed to update root folder',
                description: 'Root folder is not writable',
                variant: 'error',
            });
        });
    });
});
