import { act, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it, vi } from 'vitest';

import { useMemo, type ReactNode } from 'react';
import { RouterProvider, createMemoryRouter } from 'react-router-dom';

import { ExtensionContext, type ExtensionContextValue } from '@/extensions/ExtensionProvider';
import type { UIExtension } from '@/extensions/types';
import { UnsavedChangesBlocker, UnsavedChangesGuardProvider } from '@/hooks/useUnsavedChangesGuard';
import type { ApiSettingsGroup } from '@/hooks/useSettings';

import { ExtensionSettingsSection } from './ExtensionSettingsSection';

const mocks = vi.hoisted(() => ({
    groups: [] as unknown[],
    updateSettings: vi.fn(),
    testConnection: vi.fn(),
    toast: vi.fn(),
    updatedAt: 1,
    isLoading: false,
    error: null as Error | null,
    extensionsState: 'ready' as 'ready' | 'loading' | 'error',
    manifestLoaded: true,
    declarations: [] as UIExtension[],
}));

vi.mock('@/hooks/useSettings', () => ({
    useExtensionSettingsGroups: () => ({
        groups: mocks.groups,
        isLoading: mocks.isLoading,
        error: mocks.error,
        dataUpdatedAt: mocks.updatedAt,
    }),
    useUpdateExtensionSettingsGroup: () => ({
        updateSettings: mocks.updateSettings,
        isUpdating: false,
        error: null,
    }),
    useTestExtensionSettingsGroup: () => ({ test: mocks.testConnection, isTesting: false, error: null }),
    settingsToRecord: (settings: Array<{ key: string; value: string }>) =>
        Object.fromEntries(settings.map((setting) => [setting.key, setting.value])),
}));

vi.mock('@/components/ui/Toast', () => ({
    useToast: () => ({ toast: mocks.toast }),
}));

function ExtensionWrapper({ children }: { children: ReactNode }) {
    const value = useMemo<ExtensionContextValue>(() => {
        const manifest = mocks.manifestLoaded ? { assets: [], extensions: mocks.declarations } : null;
        return {
            state: { state: mocks.extensionsState, error: null, manifest },
            retriesExhausted: mocks.extensionsState === 'error',
            context: { apiBaseUrl: '/api', userId: 'user-1', username: 'admin', role: 'Admin' },
            getExtensionsForSlot: (slot) => manifest?.extensions.filter((extension) => extension.slot === slot) ?? [],
            retry: () => Promise.resolve(),
        };
    }, []);
    return <ExtensionContext.Provider value={value}>{children}</ExtensionContext.Provider>;
}

function makeGroup(value: string, canTest = true): ApiSettingsGroup {
    return {
        id: 'settings-group-1',
        name: 'provider',
        extensionId: 'extension-1',
        createdAt: '2026-01-01T00:00:00Z',
        settings: [
            {
                id: 'setting-1',
                settingsGroupId: 'settings-group-1',
                key: 'endpoint',
                value,
                createdAt: '2026-01-01T00:00:00Z',
            },
        ],
        schema: [{ key: 'endpoint', type: 'String', displayName: 'Endpoint' }],
        canTest,
    };
}

function makeSecretGroup(value: string, isSet: boolean): ApiSettingsGroup {
    return {
        ...makeGroup(value),
        secretSettings: { token: { isSet } },
        schema: [
            { key: 'endpoint', type: 'String', displayName: 'Endpoint' },
            { key: 'token', type: 'String', displayName: 'API Token', secret: true },
        ],
    };
}

function deferredPromise(): {
    promise: Promise<void>;
    resolve: () => void;
} {
    let resolve!: () => void;
    const promise = new Promise<void>((resolvePromise) => {
        resolve = resolvePromise;
    });
    return { promise, resolve };
}

function endpointInput(): HTMLInputElement {
    return screen.getByRole('textbox', { name: 'Endpoint' });
}

describe('ExtensionSettingsSection', () => {
    beforeEach(() => {
        vi.clearAllMocks();
        mocks.groups = [makeGroup('https://initial.example')];
        mocks.updateSettings.mockResolvedValue(undefined);
        mocks.testConnection.mockResolvedValue({ success: true, message: 'Connected' });
        mocks.updatedAt = 1;
        mocks.isLoading = false;
        mocks.error = null;
        mocks.extensionsState = 'ready';
        mocks.manifestLoaded = true;
        mocks.declarations = [];
    });

    it.each([
        [false, null, 'This extension has no configurable settings.'],
        [true, null, 'Loading settings...'],
        [false, new Error('Unavailable'), 'Failed to load settings. Unavailable'],
    ])('Render_ShowsSectionState_WhenSettingsAreUnavailable (%s)', (isLoading, error, message) => {
        // Arrange
        mocks.groups = [];
        mocks.isLoading = isLoading;
        mocks.error = error;
        // Act
        render(<ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />, {
            wrapper: ExtensionWrapper,
        });
        // Assert
        expect(screen.getByRole('heading', { name: 'Settings' })).toBeInTheDocument();
        expect(screen.getByText(message)).toBeInTheDocument();
    });

    it('disables save and sends no patch when settings are unchanged', async () => {
        const user = userEvent.setup();
        render(<ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />, {
            wrapper: ExtensionWrapper,
        });

        const saveButton = screen.getByRole('button', { name: 'Save' });
        expect(saveButton).toBeDisabled();

        await user.click(saveButton);

        expect(mocks.updateSettings).not.toHaveBeenCalled();
        expect(mocks.toast).not.toHaveBeenCalled();
    });

    it('updates a clean form when refetched settings change', async () => {
        const rendered = render(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
            { wrapper: ExtensionWrapper },
        );

        expect(endpointInput()).toHaveValue('https://initial.example');
        mocks.groups = [makeGroup('https://refetched.example')];
        rendered.rerender(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
        );

        await waitFor(() => expect(endpointInput()).toHaveValue('https://refetched.example'));
        expect(screen.queryByText('Configuration changed elsewhere')).not.toBeInTheDocument();
    });

    it('preserves a dirty draft and confirms before overwriting refetched settings', async () => {
        const user = userEvent.setup();
        const rendered = render(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
            { wrapper: ExtensionWrapper },
        );

        await user.clear(endpointInput());
        await user.type(endpointInput(), 'https://draft.example');
        mocks.groups = [makeGroup('https://external.example')];
        rendered.rerender(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
        );

        expect(await screen.findByText('Configuration changed elsewhere')).toBeInTheDocument();
        expect(endpointInput()).toHaveValue('https://draft.example');

        await user.click(screen.getByRole('button', { name: 'Save' }));
        expect(mocks.updateSettings).not.toHaveBeenCalled();
        expect(screen.getByRole('dialog', { name: 'Save over newer changes?' })).toBeInTheDocument();

        await user.click(screen.getByRole('button', { name: 'Save anyway' }));
        await waitFor(() =>
            expect(mocks.updateSettings).toHaveBeenCalledWith(
                expect.objectContaining({ values: expect.objectContaining({ endpoint: 'https://draft.example' }) }),
            ),
        );
    });

    it('keeps edits made while saving dirty and visible after the submitted snapshot succeeds', async () => {
        const user = userEvent.setup();
        const pendingSave = deferredPromise();
        mocks.updateSettings.mockReturnValueOnce(pendingSave.promise);
        const rendered = render(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
            { wrapper: ExtensionWrapper },
        );

        await user.clear(endpointInput());
        await user.type(endpointInput(), 'https://submitted.example');
        await user.click(screen.getByRole('button', { name: 'Save' }));
        await user.clear(endpointInput());
        await user.type(endpointInput(), 'https://new-draft.example');
        pendingSave.resolve();
        await waitFor(() =>
            expect(mocks.toast).toHaveBeenCalledWith(expect.objectContaining({ title: 'Settings Saved' })),
        );

        mocks.groups = [makeGroup('https://submitted.example')];
        rendered.rerender(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
        );
        await waitFor(() => expect(endpointInput()).toHaveValue('https://new-draft.example'));
        expect(screen.queryByText('Configuration changed elsewhere')).not.toBeInTheDocument();

        mocks.groups = [makeGroup('https://later-change.example')];
        rendered.rerender(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
        );
        expect(await screen.findByText('Configuration changed elsewhere')).toBeInTheDocument();
        expect(endpointInput()).toHaveValue('https://new-draft.example');
    });

    it('processes a completed refetch even when the server returns the previously observed values', async () => {
        const user = userEvent.setup();
        const rendered = render(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
            { wrapper: ExtensionWrapper },
        );

        await user.clear(endpointInput());
        await user.type(endpointInput(), 'https://submitted.example');
        await user.click(screen.getByRole('button', { name: 'Save' }));
        await waitFor(() =>
            expect(mocks.toast).toHaveBeenCalledWith(expect.objectContaining({ title: 'Settings Saved' })),
        );

        mocks.updatedAt += 1;
        rendered.rerender(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
        );

        await waitFor(() => expect(endpointInput()).toHaveValue('https://initial.example'));
        expect(screen.queryByText('Configuration changed elsewhere')).not.toBeInTheDocument();
    });

    it('retains the dirty draft and stale warning when an overwrite fails', async () => {
        const user = userEvent.setup();
        mocks.updateSettings.mockRejectedValueOnce(new Error('Save rejected'));
        const rendered = render(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
            { wrapper: ExtensionWrapper },
        );

        await user.clear(endpointInput());
        await user.type(endpointInput(), 'https://draft.example');
        mocks.groups = [makeGroup('https://external.example')];
        rendered.rerender(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
        );
        await screen.findByText('Configuration changed elsewhere');

        await user.click(screen.getByRole('button', { name: 'Save' }));
        await user.click(screen.getByRole('button', { name: 'Save anyway' }));
        await waitFor(() =>
            expect(mocks.toast).toHaveBeenCalledWith(expect.objectContaining({ title: 'Save Failed' })),
        );

        expect(screen.getByDisplayValue('https://draft.example')).toBeInTheDocument();
        expect(screen.getByText('Configuration changed elsewhere')).toBeInTheDocument();
        expect(screen.getByRole('dialog', { name: 'Save over newer changes?' })).toBeInTheDocument();
    });

    it('returns to clean after saving a secret and adopts the confirmed refetch', async () => {
        const user = userEvent.setup();
        mocks.groups = [makeSecretGroup('https://initial.example', false)];
        const rendered = render(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
            { wrapper: ExtensionWrapper },
        );

        await user.type(screen.getByLabelText('API Token'), 'new-secret');
        await user.click(screen.getByRole('button', { name: 'Save' }));
        await waitFor(() =>
            expect(mocks.toast).toHaveBeenCalledWith(expect.objectContaining({ title: 'Settings Saved' })),
        );

        mocks.groups = [makeSecretGroup('https://refetched.example', true)];
        rendered.rerender(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
        );

        await waitFor(() => expect(endpointInput()).toHaveValue('https://refetched.example'));
        expect(screen.getByLabelText('API Token')).toHaveValue('');
        expect(screen.queryByText('Configuration changed elsewhere')).not.toBeInTheDocument();
    });

    it('renders the Test action only when the settings group can be tested', () => {
        mocks.groups = [makeGroup('https://initial.example', true)];
        const rendered = render(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
            { wrapper: ExtensionWrapper },
        );
        expect(screen.getByRole('button', { name: 'Test' })).toBeInTheDocument();

        mocks.groups = [makeGroup('https://initial.example', false)];
        rendered.rerender(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
        );
        expect(screen.queryByRole('button', { name: 'Test' })).not.toBeInTheDocument();
    });

    it.each([
        ['loading', null],
        ['error', 'Extension declarations did not load, so these settings are read-only.'],
    ] as const)(
        'keeps the general form read-only while the manifest is unavailable and the loader is %s',
        (state, notice) => {
            mocks.extensionsState = state;
            mocks.manifestLoaded = false;

            render(<ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />, {
                wrapper: ExtensionWrapper,
            });

            expect(endpointInput()).toBeDisabled();
            expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled();
            expect(screen.getByRole('button', { name: 'Test' })).toBeDisabled();
            if (notice) {
                expect(screen.getByRole('alert')).toHaveTextContent(notice);
            }
        },
    );

    it.each([['ready'], ['loading'], ['error']] as const)(
        'keeps a group without a replacement editable when the manifest loaded and the loader is %s',
        (state) => {
            mocks.extensionsState = state;
            mocks.declarations = [
                {
                    id: 'declaration-1',
                    extensionId: 'extension-2',
                    name: 'Other editor',
                    slot: 'extension.settings.Magpie.Extensions.Other.provider',
                    modifier: 'Replace',
                    tagName: 'magpie-other-settings',
                    priority: 0,
                    attributes: null,
                },
            ];

            render(<ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />, {
                wrapper: ExtensionWrapper,
            });

            expect(endpointInput()).toBeEnabled();
            expect(screen.queryByRole('alert')).not.toBeInTheDocument();
        },
    );

    it.each([
        ['ready', 'magpie-undefined-settings', 'Loading settings editor...'],
        ['loading', 'magpie-example-settings', 'Loading settings editor...'],
        ['error', 'magpie-example-settings', 'The settings editor did not load.'],
    ] as const)(
        'shows no general form for a replaced group while the loader is %s and the editor is not mounted',
        (state, tagName, message) => {
            if (!customElements.get('magpie-example-settings')) {
                customElements.define('magpie-example-settings', class extends HTMLElement {});
            }
            mocks.extensionsState = state;
            mocks.declarations = [
                {
                    id: 'declaration-1',
                    extensionId: 'example-extension',
                    name: 'Example editor',
                    slot: 'extension.settings.Magpie.Extensions.Example.provider',
                    modifier: 'Replace',
                    tagName,
                    priority: 0,
                    attributes: null,
                },
            ];

            const rendered = render(
                <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
                { wrapper: ExtensionWrapper },
            );

            expect(screen.getByRole('status')).toHaveTextContent(message);
            expect(rendered.container.querySelector('magpie-example-settings')).toBeNull();
            expect(screen.queryByRole('textbox', { name: 'Endpoint' })).not.toBeInTheDocument();
            expect(screen.queryByRole('button', { name: 'Save' })).not.toBeInTheDocument();
        },
    );

    it('shows the extension editor instead of the general form when the extension replaces its group', async () => {
        if (!customElements.get('magpie-example-settings')) {
            customElements.define('magpie-example-settings', class extends HTMLElement {});
        }
        mocks.declarations = [
            {
                id: 'declaration-1',
                extensionId: 'example-extension',
                name: 'Example editor',
                slot: 'extension.settings.Magpie.Extensions.Example.provider',
                modifier: 'Replace',
                tagName: 'magpie-example-settings',
                priority: 0,
                attributes: null,
            },
        ];

        const rendered = render(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
            { wrapper: ExtensionWrapper },
        );

        await waitFor(() => expect(rendered.container.querySelector('magpie-example-settings')).not.toBeNull());
        expect(
            rendered.container.querySelector('magpie-example-settings')!.getAttribute('data-magpie-extension-id'),
        ).toBe('example-extension');
        expect(screen.queryByRole('textbox', { name: 'Endpoint' })).not.toBeInTheDocument();
        expect(screen.queryByRole('button', { name: 'Save' })).not.toBeInTheDocument();
    });

    it.each([
        ['a draft', [true], 'Unsaved Changes'],
        ['a saved draft', [true, false], 'Dashboard'],
    ] as const)('guards navigation when the replacement editor reports %s', async (_name, reports, expected) => {
        if (!customElements.get('magpie-example-settings')) {
            customElements.define('magpie-example-settings', class extends HTMLElement {});
        }
        mocks.declarations = [
            {
                id: 'declaration-1',
                extensionId: 'example-extension',
                name: 'Example editor',
                slot: 'extension.settings.Magpie.Extensions.Example.provider',
                modifier: 'Replace',
                tagName: 'magpie-example-settings',
                priority: 0,
                attributes: null,
            },
        ];
        const router = createMemoryRouter(
            [
                {
                    path: '/admin/extensions/:extensionId',
                    element: (
                        <UnsavedChangesGuardProvider>
                            <UnsavedChangesBlocker />
                            <ExtensionSettingsSection
                                extensionId="extension-1"
                                assemblyName="Magpie.Extensions.Example"
                            />
                        </UnsavedChangesGuardProvider>
                    ),
                },
                { path: '/', element: <h1>Dashboard</h1> },
            ],
            { initialEntries: ['/admin/extensions/extension-1'] },
        );
        const rendered = render(<RouterProvider router={router} />, { wrapper: ExtensionWrapper });
        await waitFor(() => expect(rendered.container.querySelector('magpie-example-settings')).not.toBeNull());

        for (const dirty of reports) {
            act(() => {
                rendered.container
                    .querySelector('magpie-example-settings')!
                    .dispatchEvent(
                        new CustomEvent('magpie-unsaved-changes', { bubbles: true, composed: true, detail: { dirty } }),
                    );
            });
        }
        await act(() => router.navigate('/'));

        expect(await screen.findByText(expected)).toBeInTheDocument();
    });

    it('renders each settings group in a sibling wrapper so groups keep their separator', () => {
        mocks.groups = [
            makeGroup('https://initial.example'),
            { ...makeGroup('https://proxy.example'), id: 'settings-group-2', name: 'proxy' },
        ];

        const rendered = render(
            <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />,
            { wrapper: ExtensionWrapper },
        );

        const wrappers = rendered.container.querySelectorAll('.extension-detail__settings-slot');
        expect(wrappers).toHaveLength(2);
        expect(wrappers[1].previousElementSibling).toBe(wrappers[0]);
        expect(wrappers[1].querySelector('[data-settings-group="proxy"]')).not.toBeNull();
    });

    it('keeps a general form draft while the extension loader recovers from an unrelated asset failure', async () => {
        const user = userEvent.setup();
        const manifest = { assets: [], extensions: [] };
        const rendered = render(
            <ExtensionContext.Provider
                value={{
                    state: { state: 'error', error: null, manifest },
                    retriesExhausted: true,
                    context: { apiBaseUrl: '/api', userId: 'user-1', username: 'admin', role: 'Admin' },
                    getExtensionsForSlot: () => [],
                    retry: () => Promise.resolve(),
                }}
            >
                <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />
            </ExtensionContext.Provider>,
        );
        await user.clear(endpointInput());
        await user.type(endpointInput(), 'https://draft.example');
        const input = endpointInput();

        for (const [state, loadedManifest, disabled] of [
            ['idle', null, true],
            ['loading', null, true],
            ['ready', manifest, false],
        ] as const) {
            rendered.rerender(
                <ExtensionContext.Provider
                    value={{
                        state: { state, error: null, manifest: loadedManifest },
                        retriesExhausted: false,
                        context: { apiBaseUrl: '/api', userId: 'user-1', username: 'admin', role: 'Admin' },
                        getExtensionsForSlot: () => [],
                        retry: () => Promise.resolve(),
                    }}
                >
                    <ExtensionSettingsSection extensionId="extension-1" assemblyName="Magpie.Extensions.Example" />
                </ExtensionContext.Provider>,
            );
            expect(endpointInput()).toBe(input);
            expect(endpointInput()).toHaveValue('https://draft.example');
            expect(endpointInput().disabled).toBe(disabled);
        }

        expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled();
    });
});
