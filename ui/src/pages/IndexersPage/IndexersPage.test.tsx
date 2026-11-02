import { render, screen, within, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi, beforeEach } from 'vitest';
import { MemoryRouter, useNavigate } from 'react-router-dom';
import { QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';

import { ToastList, ToastProvider, ToastStateProvider, ToastViewport } from '@/components/ui/Toast';
import { TooltipProvider } from '@/components/ui/Tooltip';
import { SchemaDataType } from '@/hooks/useProviderSchema';
import type { ApiIndexer, ApiIndexerConnection, IndexerFeedItem, ConfiguredConnectionRow } from '@/hooks/useIndexers';
import { createTestQueryClient } from '@/test/providerTypesTestQueryClient';

import { IndexersPage } from './IndexersPage';

const mockIndexers: ApiIndexer[] = [
    {
        id: 'idx-1',
        name: 'NZBgeek',
        providerType: 'newznab',
        availability: 'Public',
        categories: ['Movies', 'TV'],
        languages: ['en'],
        connectionCount: 2,
        createdAt: '2024-01-01T00:00:00Z',
    },
    {
        id: 'idx-2',
        name: 'IPTorrents',
        providerType: 'torznab',
        availability: 'Private',
        categories: ['Anime'],
        languages: ['ja'],
        connectionCount: 1,
        createdAt: '2024-01-02T00:00:00Z',
    },
    {
        id: 'idx-3',
        name: 'Jackett',
        providerType: 'torznab',
        availability: 'SemiPrivate',
        categories: [],
        languages: [],
        connectionCount: 0,
        createdAt: '2024-01-03T00:00:00Z',
    },
];

function conn(
    id: string,
    indexerId: string,
    name: string,
    status: ApiIndexerConnection['status'],
): ApiIndexerConnection {
    return {
        id,
        indexerId,
        name,
        enabled: true,
        status,
        settings: { url: 'https://x.test' },
        createdAt: '2024-01-01T00:00:00Z',
    };
}

const mockRows: ConfiguredConnectionRow[] = [
    { connection: conn('c-1', 'idx-1', 'NZBgeek US', 'Healthy'), indexer: mockIndexers[0] },
    { connection: conn('c-2', 'idx-1', 'NZBgeek EU', 'Healthy'), indexer: mockIndexers[0] },
    { connection: conn('c-3', 'idx-2', 'IPTorrents', 'Unhealthy'), indexer: mockIndexers[1] },
];

const mockFeeds: IndexerFeedItem[] = [
    {
        id: 'feed-1',
        name: 'Prowlarr Sync',
        description: 'Sync from Prowlarr',
        provider: 'prowlarr',
        enabled: true,
        lastSync: '2024-01-15T09:00:00Z',
        createdAt: '2024-01-01T00:00:00Z',
        settings: {},
    },
];

const mockCreateIndexer = vi.fn().mockResolvedValue(mockIndexers[0]);
const mockTestConnection = vi.fn().mockResolvedValue({ success: true, message: 'Connected.' });
const mockDeleteConnection = vi.fn().mockResolvedValue(undefined);
const mockUpdateConnection = vi.fn().mockResolvedValue(undefined);
const mockCreateConnection = vi.fn().mockResolvedValue(undefined);

vi.mock('@/hooks/useIndexers', async (importOriginal) => {
    const actual = await importOriginal<typeof import('@/hooks/useIndexers')>();
    return {
        ...actual,
        useIndexers: () => ({
            indexers: mockIndexers,
            feeds: mockFeeds,
            isLoading: false,
            isLoadingIndexers: false,
            isLoadingFeeds: false,
            error: null,
            createIndexer: mockCreateIndexer,
            isCreatingIndexer: false,
            createFeed: vi.fn(),
            updateFeed: vi.fn(),
            toggleFeedEnabled: vi.fn(),
            deleteFeed: vi.fn(),
            isCreatingFeed: false,
            isUpdatingFeed: false,
            refetch: vi.fn(),
        }),
        useAllIndexerConnections: () => ({ rows: mockRows, isLoading: false }),
        useIndexerConnectionMutations: () => ({
            createConnection: mockCreateConnection,
            updateConnection: mockUpdateConnection,
            deleteConnection: mockDeleteConnection,
            testConnection: mockTestConnection,
            isUpdating: false,
            isDeleting: false,
            isTesting: false,
        }),
    };
});

vi.mock('@/hooks/useProviderSchema', async (importOriginal) => {
    const actual = await importOriginal<typeof import('@/hooks/useProviderSchema')>();
    return {
        ...actual,
        useIndexerInstanceSchema: () => ({ data: [], isLoading: false }),
    };
});

const mockApiPost = vi.fn().mockResolvedValue({ success: true, message: 'Connected.' });
vi.mock('@/lib/api', async (importOriginal) => {
    const actual = await importOriginal<typeof import('@/lib/api')>();
    return {
        ...actual,
        apiPost: (...args: unknown[]) => mockApiPost(...args),
    };
});

function TestWrapper({
    children,
    url = '/',
    catalogOnly = false,
}: {
    children: ReactNode;
    url?: string;
    catalogOnly?: boolean;
}) {
    const queryClient = createTestQueryClient(
        catalogOnly
            ? { indexers: [] }
            : {
                  indexers: ['newznab', 'torznab'],
                  schemas: {
                      indexers: {
                          newznab: [
                              { key: 'url', type: SchemaDataType.String, displayName: 'URL', required: true },
                              { key: 'apiKey', type: SchemaDataType.String, displayName: 'API Key', secret: true },
                          ],
                      },
                  },
              },
    );
    return (
        <QueryClientProvider client={queryClient}>
            <MemoryRouter initialEntries={[url]}>
                <TooltipProvider>
                    <ToastProvider>
                        <ToastStateProvider>
                            {children}
                            <ToastList />
                            <ToastViewport />
                        </ToastStateProvider>
                    </ToastProvider>
                </TooltipProvider>
            </MemoryRouter>
        </QueryClientProvider>
    );
}

function HistoryControls() {
    const navigate = useNavigate();
    return <button onClick={() => navigate(-1)}>Back</button>;
}

function dataRows() {
    const table = screen.getByRole('grid');
    return within(table)
        .getAllByRole('row')
        .filter((r) => within(r).queryAllByRole('gridcell').length > 0);
}

beforeEach(() => {
    vi.clearAllMocks();
});

afterEach(() => {
    vi.unstubAllGlobals();
});

describe('IndexersPage structure', () => {
    it('Tabs_ShowsConfigured_WhenUrlTabIsUnknown', () => {
        // Act
        render(
            <TestWrapper url="/?tab=bogus">
                <IndexersPage />
            </TestWrapper>,
        );

        // Assert
        expect(screen.getByRole('tab', { name: /Configured/ })).toHaveAttribute('aria-selected', 'true');
        expect(screen.getByRole('switch', { name: /disable nzbgeek eu/i })).toBeInTheDocument();
    });

    it('Catalog_DoesNotInheritConfiguredProvider_WhenSwitchingTabs', async () => {
        // Arrange
        const user = userEvent.setup();
        render(
            <TestWrapper url="/?configuredProvider=newznab">
                <IndexersPage />
            </TestWrapper>,
        );
        expect(screen.queryByText('IPTorrents')).not.toBeInTheDocument();

        // Act
        await user.click(screen.getByRole('tab', { name: /Available/ }));

        // Assert
        expect(await screen.findByText('IPTorrents')).toBeInTheDocument();
    });

    it('Tabs_RestoresPreviousTab_WhenNavigatingBack', async () => {
        // Arrange
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
                <HistoryControls />
            </TestWrapper>,
        );

        // Act
        await user.click(screen.getByRole('tab', { name: /Available/ }));

        // Assert
        expect(screen.getByRole('tab', { name: /Available/ })).toHaveAttribute('aria-selected', 'true');

        // Act
        await user.click(screen.getByRole('button', { name: 'Back' }));

        // Assert
        expect(screen.getByRole('tab', { name: /Configured/ })).toHaveAttribute('aria-selected', 'true');
        expect(screen.getByRole('tab', { name: /Available/ })).toHaveAttribute('aria-selected', 'false');
    });

    it('renders the three subtabs: Configured, Available, Feeds', () => {
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        expect(document.querySelector('[data-tab="configured"]')).toBeInTheDocument();
        expect(document.querySelector('[data-tab="available"]')).toBeInTheDocument();
        expect(document.querySelector('[data-tab="feeds"]')).toBeInTheDocument();
    });

    it('uses the page-level description', () => {
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        expect(screen.getByText('Connections to release indexers and feeds.')).toBeInTheDocument();
    });

    it('shows the configured-instance count (connections) in the Configured tab label', () => {
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        expect(screen.getAllByTestId('indexers-page__tab-count')[0]).toHaveTextContent('3');
    });

    it('the Available tab counts every definition in the catalog', () => {
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        const availableTab = document.querySelector('[data-tab="available"]');
        expect(availableTab?.querySelector('[data-testid="indexers-page__tab-count"]')).toHaveTextContent('3');
    });
});

describe('Configured tab (table, row per connection)', () => {
    it('describes the area as a configured instance of an indexer', () => {
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        expect(screen.getByText('Configured instance of an indexer.')).toBeInTheDocument();
    });

    it('opens the direct add indexer form from the quick action without switching tabs', async () => {
        // Arrange
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        // Act
        const addAction = document.querySelector('.quick-actions-button [data-action="add-indexer"]');
        expect(addAction).toHaveAccessibleName('Add Indexer');
        await user.click(addAction as HTMLElement);

        // Assert
        await waitFor(() => {
            expect(document.querySelector('[data-component="indexer-form"]')).toBeInTheDocument();
        });
        expect(document.querySelector('[data-tab="configured"]')).toHaveAttribute('data-state', 'active');
        expect(mockCreateIndexer).not.toHaveBeenCalled();
    });

    it('offers the Available catalog when no direct providers are installed', async () => {
        const user = userEvent.setup();
        render(
            <TestWrapper catalogOnly>
                <IndexersPage />
            </TestWrapper>,
        );

        await user.click(document.querySelector<HTMLElement>('.quick-actions-button [data-action="add-indexer"]')!);
        await user.click(await screen.findByRole('button', { name: 'Browse available indexers' }));

        expect(screen.getByRole('tab', { name: /Available/ })).toHaveAttribute('aria-selected', 'true');
        expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    });

    it('tests and creates a direct indexer from the header Add Indexer button', async () => {
        // Arrange
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        // Act
        const headerAddButton = document.querySelector('.indexers-page__header-actions [data-action="add-indexer"]');
        await user.click(headerAddButton as HTMLElement);

        const dialog = await screen.findByRole('dialog');
        await user.click(within(dialog).getByRole('combobox', { name: 'Integration' }));
        await user.click(screen.getByRole('option', { name: 'newznab' }));
        await user.type(within(dialog).getByLabelText(/Name/), '  DrunkenSlug  ');
        await user.type(await within(dialog).findByLabelText(/URL/), 'https://api.drunkenslug.com');
        await user.type(within(dialog).getByLabelText('API Key'), 'slug-secret');

        await user.click(within(dialog).getByRole('button', { name: 'Test' }));
        await waitFor(() => {
            expect(mockApiPost).toHaveBeenCalledWith(
                '/indexers/test',
                { providerType: 'newznab', settings: { url: 'https://api.drunkenslug.com', apiKey: 'slug-secret' } },
                { signal: expect.any(AbortSignal) },
            );
        });
        expect(mockCreateIndexer).not.toHaveBeenCalled();
        await waitFor(() => expect(within(dialog).getByRole('button', { name: 'Save' })).toBeEnabled());

        await user.click(within(dialog).getByRole('button', { name: 'Save' }));

        // Assert
        await waitFor(() => {
            expect(mockCreateIndexer).toHaveBeenCalledWith({
                name: 'DrunkenSlug',
                providerType: 'newznab',
                description: undefined,
                settings: { url: 'https://api.drunkenslug.com', apiKey: 'slug-secret' },
            });
        });
        await waitFor(() => {
            expect(document.querySelector('[data-component="indexer-form"]')).not.toBeInTheDocument();
        });
    });

    it('keeps the direct form and its settings available for retry when creation fails', async () => {
        // Arrange
        const user = userEvent.setup();
        mockCreateIndexer.mockRejectedValueOnce(new Error('Indexer already exists'));
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );
        await user.click(
            document.querySelector('.indexers-page__header-actions [data-action="add-indexer"]') as HTMLElement,
        );
        const dialog = within(await screen.findByRole('dialog'));
        await user.click(dialog.getByRole('combobox', { name: 'Integration' }));
        await user.click(screen.getByRole('option', { name: 'newznab' }));
        await user.type(dialog.getByLabelText(/Name/), 'Example');
        await user.type(await dialog.findByLabelText(/URL/), 'https://indexer.test');
        await user.type(dialog.getByLabelText('API Key'), 'secret');

        // Act
        await user.click(dialog.getByRole('button', { name: 'Save' }));

        // Assert
        expect(await screen.findByText('Indexer already exists')).toBeInTheDocument();
        expect(dialog.getByLabelText(/Name/)).toHaveValue('Example');
        expect(dialog.getByLabelText('API Key')).toHaveValue('secret');
        expect(dialog.getByRole('button', { name: 'Save' })).toBeEnabled();
    });

    it('aborts a direct test when the form is discarded', async () => {
        // Arrange
        const user = userEvent.setup();
        mockApiPost.mockImplementationOnce(
            (_path, _body, { signal }: { signal: AbortSignal }) =>
                new Promise((_resolve, reject) => signal.addEventListener('abort', () => reject(signal.reason))),
        );
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );
        await user.click(
            document.querySelector('.indexers-page__header-actions [data-action="add-indexer"]') as HTMLElement,
        );
        const dialog = within(await screen.findByRole('dialog'));
        await user.click(dialog.getByRole('combobox', { name: 'Integration' }));
        await user.click(screen.getByRole('option', { name: 'torznab' }));
        await user.click(dialog.getByRole('button', { name: 'Test' }));
        await waitFor(() => expect(mockApiPost).toHaveBeenCalledOnce());
        const signal = mockApiPost.mock.calls[0][2].signal as AbortSignal;

        // Act
        await user.click(dialog.getByRole('button', { name: 'Cancel' }));
        await user.click(await screen.findByRole('button', { name: 'Discard Changes' }));

        // Assert
        await waitFor(() => expect(signal.aborted).toBe(true));
        expect(mockCreateIndexer).not.toHaveBeenCalled();
        expect(document.querySelector('[data-component="toast"]')).not.toBeInTheDocument();
    });

    it('renders one row per connection, not per indexer', () => {
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        expect(dataRows()).toHaveLength(3);
        expect(screen.getByText('NZBgeek US')).toBeInTheDocument();
        expect(screen.getByText('NZBgeek EU')).toBeInTheDocument();
    });

    it('keeps a long unbroken connection name contained with the full name available', () => {
        const longName = `IndexerConnection${'UnbrokenNameSegment'.repeat(8)}`;
        mockRows.push({ connection: conn('c-long', 'idx-1', longName, 'Healthy'), indexer: mockIndexers[0] });
        try {
            render(
                <TestWrapper>
                    <IndexersPage />
                </TestWrapper>,
            );

            const name = screen.getByTitle(longName).querySelector('.indexers-table__name-text');
            expect(name).toHaveTextContent(longName);
            expect(name?.closest('[data-column="name"]')).toBeInTheDocument();
        } finally {
            mockRows.pop();
        }
    });

    it('renders the full "Enabled" column header label', () => {
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        const enabledHeader = screen
            .getAllByRole('columnheader')
            .find((cell) => cell.getAttribute('data-column') === 'enabled');
        expect(enabledHeader).toBeDefined();
        expect(enabledHeader).toHaveTextContent('Enabled');
    });

    it('exposes test, enable toggle, edit and delete per connection row', () => {
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        expect(document.querySelectorAll('[data-action="test"]').length).toBe(3);
        expect(document.querySelectorAll('[data-action="toggle-enabled"]').length).toBe(3);
        expect(document.querySelectorAll('[data-action="edit"]').length).toBe(3);
        expect(document.querySelectorAll('[data-action="delete"]').length).toBe(3);
    });

    it('toggles a connection through updateConnection with only an enabled patch', async () => {
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        const toggle = screen.getByRole('switch', { name: /disable nzbgeek eu/i });
        await user.click(toggle);

        await waitFor(() => {
            expect(mockUpdateConnection).toHaveBeenCalledWith('idx-1', 'c-2', {
                enabled: { value: false },
            });
        });
    });

    it('keeps the instance enabled and surfaces the server error detail when the toggle fails', async () => {
        mockUpdateConnection.mockRejectedValueOnce(new Error('Indexer connection is locked.'));
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        await user.click(screen.getByRole('switch', { name: /disable nzbgeek eu/i }));

        await waitFor(() => {
            expect(screen.getByText('Indexer connection is locked.')).toBeInTheDocument();
        });
        expect(screen.getByRole('switch', { name: /disable nzbgeek eu/i })).toBeChecked();
    });

    it('tests the targeted connection by id', async () => {
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        const testButton = screen.getByRole('button', { name: /^test nzbgeek eu$/i });
        await user.click(testButton);

        await waitFor(() => {
            expect(mockTestConnection).toHaveBeenCalledWith('idx-1', 'c-2');
        });
    });

    it('deletes the targeted connection after confirming', async () => {
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        await user.click(screen.getByRole('button', { name: /^delete nzbgeek eu$/i }));
        await waitFor(() => {
            expect(screen.getByText('Delete Indexer Instance')).toBeInTheDocument();
        });
        await user.click(screen.getByRole('button', { name: /^delete$/i }));

        await waitFor(() => {
            expect(mockDeleteConnection).toHaveBeenCalledWith('idx-1', 'c-2');
        });
    });

    it('names every bulk action button for assistive technology', async () => {
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        await user.click(screen.getByLabelText('Select NZBgeek US'));
        await user.click(screen.getByLabelText('Select NZBgeek EU'));

        expect(document.querySelector('[data-action="bulk-search"]')).toHaveAccessibleName('Search selected indexers');
        expect(document.querySelector('[data-action="bulk-test"]')).toHaveAccessibleName('Test selected indexers');
        expect(document.querySelector('[data-action="bulk-delete"]')).toHaveAccessibleName('Delete selected indexers');
    });
});

describe('Configured tab bulk test', () => {
    it('shows each instance message when every bulk test succeeds', async () => {
        mockTestConnection.mockImplementation((_indexerId: string, connectionId: string) =>
            Promise.resolve({
                success: true,
                message: connectionId === 'c-1' ? 'NZBgeek US reachable.' : 'IPTorrents reachable.',
            }),
        );
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        await user.click(screen.getByLabelText('Select NZBgeek US'));
        await user.click(screen.getByLabelText('Select IPTorrents'));
        await user.click(screen.getByRole('button', { name: 'Test selected indexers' }));

        await waitFor(() => {
            expect(screen.getByText('NZBgeek US reachable.')).toBeInTheDocument();
        });
        expect(screen.getByText('IPTorrents reachable.')).toBeInTheDocument();
        expect(document.querySelectorAll('[data-component="toast"]')).toHaveLength(2);
    });

    it('leaves a failed instance selected with its message when a bulk test fails', async () => {
        mockTestConnection.mockImplementation((_indexerId: string, connectionId: string) =>
            Promise.resolve(
                connectionId === 'c-2'
                    ? { success: false, message: 'NZBgeek EU timed out.' }
                    : { success: true, message: 'Reachable.' },
            ),
        );
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        await user.click(screen.getByLabelText('Select NZBgeek US'));
        await user.click(screen.getByLabelText('Select NZBgeek EU'));
        await user.click(screen.getByRole('button', { name: 'Test selected indexers' }));

        await waitFor(() => {
            expect(screen.getByText('NZBgeek EU timed out.')).toBeInTheDocument();
        });
        expect(screen.getByLabelText('Select NZBgeek EU')).toBeChecked();
        expect(screen.getByLabelText('Select NZBgeek US')).not.toBeChecked();
        expect(screen.queryByText(/remain selected/)).not.toBeInTheDocument();
    });

    it('reports a rejected bulk request once and leaves the instance selected', async () => {
        mockTestConnection.mockImplementation((_indexerId: string, connectionId: string) =>
            connectionId === 'c-2'
                ? Promise.reject(new Error('Network unavailable.'))
                : Promise.resolve({ success: true, message: 'Reachable.' }),
        );
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        await user.click(screen.getByLabelText('Select NZBgeek US'));
        await user.click(screen.getByLabelText('Select NZBgeek EU'));
        await user.click(screen.getByRole('button', { name: 'Test selected indexers' }));

        expect(await screen.findByText('Network unavailable.')).toBeInTheDocument();
        expect(screen.getByLabelText('Select NZBgeek EU')).toBeChecked();
        expect(screen.getByLabelText('Select NZBgeek US')).not.toBeChecked();
        expect(screen.getAllByText('Network unavailable.')).toHaveLength(1);
        expect(screen.queryByText(/remain selected/)).not.toBeInTheDocument();
    });
});

describe('Configured tab (mobile card collapse)', () => {
    it('marks the name and status cells as header role, other labeled cells as field role, and the select column as hidden (no layout-participating checkbox)', () => {
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        expect(screen.getByText('NZBgeek US').closest('[data-column="name"]')).toHaveAttribute(
            'data-mobile-role',
            'header',
        );
        expect(document.querySelector('td[data-column="status"]')).toHaveAttribute('data-mobile-role', 'header');
        expect(document.querySelector('td[data-column="indexer"]')).toHaveAttribute('data-mobile-role', 'field');
        expect(document.querySelector('td[data-column="lastChecked"]')).toHaveAttribute('data-mobile-role', 'field');
        expect(document.querySelector('td[data-column="actions"]')).toHaveAttribute('data-mobile-role', 'actions');
        expect(document.querySelector('td[data-column="select"]')).toHaveAttribute('data-mobile-role', 'hidden');
    });

    it('hides the read-only Enabled badge column on mobile since the relocated toggle already shows it', () => {
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        expect(document.querySelector('td[data-column="enabled"]')).toHaveAttribute('data-mobile-role', 'hidden');
    });

    it('marks the relocated toggle icon so mobile CSS can hide it, leaving label + switch only', () => {
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        const toggle = document.querySelector('.card-actions__toggle');
        expect(toggle?.querySelector('.card-actions__toggle-icon')).toBeInTheDocument();
        expect(toggle?.querySelector('.card-actions__toggle-label')).toHaveTextContent('Enabled');
    });

    it('clears any selection made while exiting selection mode', async () => {
        vi.stubGlobal('innerWidth', 390);
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        await user.click(screen.getByRole('button', { name: 'Select' }));
        await user.click(screen.getByLabelText('Select NZBgeek US'));
        expect(
            screen.getByRole('button', { name: 'Select' }).closest('[data-component="mobile-list-toolbar"]'),
        ).toBeInTheDocument();
        expect(screen.getByLabelText('Select NZBgeek US')).toBeChecked();

        await user.click(screen.getByRole('button', { name: 'Select', pressed: true }));
        await user.click(screen.getByRole('button', { name: 'Select' }));

        expect(screen.getByLabelText('Select NZBgeek US')).not.toBeChecked();
    });
});

describe('Available tab (table + Configure button)', () => {
    async function gotoAvailable(user: ReturnType<typeof userEvent.setup>) {
        await user.click(screen.getByRole('tab', { name: /available/i }));
    }

    it('lists ALL definitions including already-configured ones', async () => {
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );
        await gotoAvailable(user);

        expect(dataRows()).toHaveLength(3);
    });

    it('keeps a long unbroken definition name contained with the full name available', async () => {
        const longName = `IndexerDefinition${'UnbrokenNameSegment'.repeat(8)}`;
        mockIndexers.push({
            id: 'idx-long',
            name: longName,
            providerType: 'newznab',
            availability: 'Public',
            categories: ['Movies'],
            languages: ['en'],
            connectionCount: 0,
            createdAt: '2024-01-04T00:00:00Z',
        });
        try {
            const user = userEvent.setup();
            render(
                <TestWrapper>
                    <IndexersPage />
                </TestWrapper>,
            );
            await gotoAvailable(user);

            const name = screen.getByTitle(longName);
            expect(name).toHaveClass('available-catalog__name');
            expect(name.closest('[data-column="name"]')).toBeInTheDocument();
        } finally {
            mockIndexers.pop();
        }
    });

    it('shows a configured-count badge on definitions that already have connections', async () => {
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );
        await gotoAvailable(user);

        const badges = screen.getAllByTestId('catalog-configured-badge');
        expect(badges.length).toBe(2);
    });

    it('exposes provider, language, category and availability column filters', async () => {
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );
        await gotoAvailable(user);

        expect(screen.getByRole('button', { name: /filter by provider/i })).toBeInTheDocument();
        expect(screen.getByRole('button', { name: /filter by languages/i })).toBeInTheDocument();
        expect(screen.getByRole('button', { name: /filter by categories/i })).toBeInTheDocument();
        expect(screen.getByRole('button', { name: /filter by availability/i })).toBeInTheDocument();
    });

    it('opens the configure dialog via the per-row Configure button', async () => {
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );
        await gotoAvailable(user);

        const configure = screen.getAllByRole('button', { name: /^configure$/i });
        expect(configure.length).toBe(3);
        await user.click(configure[0]);

        await waitFor(() => {
            expect(document.querySelector('[data-component="configure-instance"]')).toBeInTheDocument();
        });
    });
});

describe('Configure dialog (test + close-on-add)', () => {
    async function openAddDialog(user: ReturnType<typeof userEvent.setup>) {
        await user.click(screen.getByRole('tab', { name: /available/i }));
        const jackettRow = screen.getByRole('grid').querySelector('[data-row-id="idx-3"]') as HTMLElement;
        await user.click(jackettRow.querySelector('[data-action="configure"]') as HTMLElement);
        await waitFor(() => {
            expect(document.querySelector('[data-component="configure-instance"]')).toBeInTheDocument();
        });
    }

    it('runs a pre-save test with the configured instance settings', async () => {
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );
        await openAddDialog(user);

        await user.click(document.querySelector('[data-action="test-instance"]') as HTMLElement);

        await waitFor(() => {
            expect(mockApiPost).toHaveBeenCalledWith(
                '/indexers/test',
                { id: 'idx-3', providerType: 'torznab', settings: {} },
                { signal: expect.any(AbortSignal) },
            );
        });
    });

    it('closes after a successful add', async () => {
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );
        await openAddDialog(user);

        await user.click(document.querySelector('[data-action="add-instance"]') as HTMLElement);

        await waitFor(() => {
            expect(mockCreateConnection).toHaveBeenCalledWith('idx-3', expect.objectContaining({ enabled: true }));
        });

        await waitFor(() => {
            expect(document.querySelector('[data-component="configure-instance"]')).not.toBeInTheDocument();
        });
    });
});

describe('Feeds tab (table)', () => {
    it('renders feed rows when the Feeds tab is selected', async () => {
        const user = userEvent.setup();
        render(
            <TestWrapper>
                <IndexersPage />
            </TestWrapper>,
        );

        await user.click(screen.getByRole('tab', { name: /feeds/i }));

        expect(screen.getByRole('grid')).toBeInTheDocument();
        expect(screen.getByText('Prowlarr Sync')).toBeInTheDocument();
    });

    it('keeps a long unbroken feed name contained with the full name available', async () => {
        const longName = `IndexerFeed${'UnbrokenNameSegment'.repeat(8)}`;
        mockFeeds.push({
            ...mockFeeds[0],
            id: 'feed-long',
            name: longName,
            description: `Description${'UnbrokenDescriptionSegment'.repeat(6)}`,
        });
        try {
            const user = userEvent.setup();
            render(
                <TestWrapper>
                    <IndexersPage />
                </TestWrapper>,
            );

            await user.click(screen.getByRole('tab', { name: /feeds/i }));

            const name = screen.getByTitle(longName).querySelector('.indexers-table__name-text');
            expect(name).toHaveTextContent(longName);
            expect(name?.closest('[data-column="name"]')).toBeInTheDocument();
        } finally {
            mockFeeds.pop();
        }
    });
});
