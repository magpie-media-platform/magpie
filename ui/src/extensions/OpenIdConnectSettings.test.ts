import { fireEvent, waitFor } from '@testing-library/react';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';

import source from '../../../src/Magpie.Extensions.OpenIdConnect/Assets/openid-connect-settings.js?raw';
import template from '../../../src/Magpie.Extensions.Wikidata/Assets/metadata-settings.html?raw';

const extensionId = 'bd62432c-3a87-4ea6-9ef6-08b109d52377';
const fetchSettings = vi.fn();
const savedSettings = [
    { key: 'enabled', value: 'true' },
    { key: 'displayName', value: 'Authelia' },
    { key: 'authority', value: 'https://auth.example.test' },
    { key: 'clientId', value: 'magpie' },
    { key: 'scopes', value: 'openid profile email groups' },
    { key: 'usernameClaim', value: 'preferred_username' },
    { key: 'emailClaim', value: 'email' },
    { key: 'roleClaim', value: 'groups' },
    { key: 'adminValues', value: 'magpie-admins' },
    { key: 'autoRegister', value: 'true' },
];
let settings = savedSettings;
let signIns = [{ name: 'Authelia', path: '/api/oidc/login' }];
let saveError: Error | null = null;
let loadError: Error | null = null;
let signInsError: Error | null = null;
let reloadError: Error | null = null;
let saved = false;
let reports: boolean[] = [];
let element: HTMLElement;

describe('OpenID Connect extension settings', () => {
    beforeAll(async () => {
        const ready = vi.fn();
        Object.defineProperty(document, 'currentScript', {
            configurable: true,
            value: {
                magpieExtensionContext: {
                    fetch: fetchSettings,
                    apiBaseUrl: '/api',
                    loadAssetText: () => Promise.resolve(template),
                    waitUntil: ready,
                },
            },
        });
        window.eval(source);
        await ready.mock.calls[0][0];
        Reflect.deleteProperty(document, 'currentScript');
    });

    beforeEach(async () => {
        vi.stubGlobal('isSecureContext', true);
        settings = savedSettings;
        signIns = [{ name: 'Authelia', path: '/api/oidc/login' }];
        saveError = null;
        loadError = null;
        signInsError = null;
        reloadError = null;
        saved = false;
        reports = [];
        fetchSettings.mockReset();
        fetchSettings.mockImplementation((path: string, init: { method: string }) => {
            if (init.method === 'PATCH') {
                saved = saveError === null;
                return saveError ? Promise.reject(saveError) : Promise.resolve({});
            }
            if (path === '/auth/sign-ins') {
                return signInsError
                    ? Promise.reject(signInsError)
                    : Promise.resolve({ json: () => Promise.resolve(signIns) });
            }
            if (loadError || (saved && reloadError)) {
                return Promise.reject(loadError ?? reloadError);
            }
            return Promise.resolve({
                json: () => Promise.resolve({ settings, secretSettings: { clientSecret: { isSet: true } } }),
            });
        });
        element = document.createElement('magpie-openid-connect-settings');
        element.addEventListener('magpie-unsaved-changes', (event) =>
            reports.push((event as CustomEvent<{ dirty: boolean }>).detail.dirty),
        );
        element.setAttribute('data-magpie-extension-id', extensionId);
        element.setAttribute('data-magpie-api-base', '/api');
        document.body.append(element);
        await waitFor(() =>
            expect(element.shadowRoot!.querySelector<HTMLInputElement>('[name=emailClaim]')!).not.toBeNull(),
        );
    });

    afterEach(() => {
        vi.unstubAllGlobals();
        element.remove();
    });

    it('stores an explicit empty email claim instead of removing it', async () => {
        fireEvent.input(element.shadowRoot!.querySelector<HTMLInputElement>('[name=emailClaim]')!, {
            target: { value: '' },
        });
        fireEvent.submit(element.shadowRoot!.querySelector('form')!);

        await waitFor(() =>
            expect(fetchSettings.mock.calls.filter(([, init]) => init?.method === 'PATCH')).toHaveLength(1),
        );
        expect(fetchSettings.mock.calls.filter(([, init]) => init?.method === 'PATCH')[0]).toEqual([
            '/oidc/settings',
            { method: 'PATCH', body: { settings: { update: { emailClaim: '' } } }, baseUrl: '/api' },
        ]);
    });

    it('adds only the edited email claim when other settings still use defaults', async () => {
        element.remove();
        settings = savedSettings.filter((setting) => !['emailClaim', 'autoRegister'].includes(setting.key));
        element = document.createElement('magpie-openid-connect-settings');
        element.setAttribute('data-magpie-extension-id', extensionId);
        element.setAttribute('data-magpie-api-base', '/api');
        document.body.append(element);
        await waitFor(() =>
            expect(element.shadowRoot!.querySelector<HTMLInputElement>('[name=emailClaim]')!.value).toBe('email'),
        );

        fireEvent.input(element.shadowRoot!.querySelector<HTMLInputElement>('[name=emailClaim]')!, {
            target: { value: '' },
        });
        fireEvent.submit(element.shadowRoot!.querySelector('form')!);

        await waitFor(() =>
            expect(fetchSettings.mock.calls.filter(([, init]) => init?.method === 'PATCH')).toHaveLength(1),
        );
        expect(fetchSettings.mock.calls.filter(([, init]) => init?.method === 'PATCH')[0][1].body.settings.add).toEqual(
            { emailClaim: '' },
        );
    });

    it('reports no changes without a request when nothing changed', async () => {
        fireEvent.submit(element.shadowRoot!.querySelector('form')!);

        await waitFor(() =>
            expect(element.shadowRoot!.querySelector('[data-status]')!.textContent).toBe('No changes to save.'),
        );
        expect(fetchSettings.mock.calls.filter(([, init]) => init?.method === 'PATCH')).toHaveLength(0);
    });

    it('sends a new client secret only to the plugin endpoint', async () => {
        expect(element.shadowRoot!.querySelector<HTMLInputElement>('[name=clientSecret]')!.placeholder).toBe(
            '********',
        );

        fireEvent.input(element.shadowRoot!.querySelector<HTMLInputElement>('[name=clientSecret]')!, {
            target: { value: ' new-secret ' },
        });
        fireEvent.submit(element.shadowRoot!.querySelector('form')!);

        await waitFor(() =>
            expect(fetchSettings.mock.calls.filter(([, init]) => init?.method === 'PATCH')).toHaveLength(1),
        );
        expect(fetchSettings.mock.calls.filter(([, init]) => init?.method === 'PATCH')[0]).toEqual([
            '/oidc/settings',
            { method: 'PATCH', body: { settings: { update: { clientSecret: ' new-secret ' } } }, baseUrl: '/api' },
        ]);
    });

    it.each([
        ['True', 'FALSE'],
        ['1', '0'],
    ])('reads enabled=%s and autoRegister=%s without rewriting them', async (enabled, autoRegister) => {
        element.remove();
        settings = [
            { key: 'enabled', value: enabled },
            { key: 'displayName', value: 'Authelia' },
            { key: 'authority', value: 'https://auth.example.test' },
            { key: 'clientId', value: 'magpie' },
            { key: 'scopes', value: 'openid profile email groups' },
            { key: 'usernameClaim', value: 'preferred_username' },
            { key: 'emailClaim', value: 'email' },
            { key: 'roleClaim', value: 'groups' },
            { key: 'adminValues', value: 'magpie-admins' },
            { key: 'autoRegister', value: autoRegister },
        ];
        element = document.createElement('magpie-openid-connect-settings');
        element.setAttribute('data-magpie-extension-id', extensionId);
        element.setAttribute('data-magpie-api-base', '/api');
        document.body.append(element);
        await waitFor(() =>
            expect(element.shadowRoot!.querySelector<HTMLInputElement>('[name=enabled]')!.checked).toBe(true),
        );

        fireEvent.submit(element.shadowRoot!.querySelector('form')!);

        expect(element.shadowRoot!.querySelector<HTMLInputElement>('[name=autoRegister]')!.checked).toBe(false);
        await waitFor(() =>
            expect(element.shadowRoot!.querySelector('[data-status]')!.textContent).toBe('No changes to save.'),
        );
        expect(fetchSettings.mock.calls.filter(([, init]) => init?.method === 'PATCH')).toHaveLength(0);
    });

    it('shows that the saved settings do not make sign-in available', async () => {
        element.remove();
        signIns = [];
        element = document.createElement('magpie-openid-connect-settings');
        element.setAttribute('data-magpie-extension-id', extensionId);
        element.setAttribute('data-magpie-api-base', '/api');
        document.body.append(element);

        await waitFor(() =>
            expect(element.shadowRoot!.querySelector('[data-status]')!.textContent).toBe(
                'Sign-in is not available with the saved settings. Check that the issuer URL uses HTTPS and that ' +
                    'the client ID is set, then enter the client secret again on this page.',
            ),
        );
        expect(element.shadowRoot!.querySelector('[data-status]')!.getAttribute('data-kind')).toBe('error');
    });

    it('warns that sign-in needs HTTPS when the browser would drop the sign-in cookies', async () => {
        element.remove();
        vi.stubGlobal('isSecureContext', false);
        element = document.createElement('magpie-openid-connect-settings');
        element.setAttribute('data-magpie-extension-id', extensionId);
        element.setAttribute('data-magpie-api-base', '/api');
        document.body.append(element);

        await waitFor(() =>
            expect(element.shadowRoot!.querySelector('[data-status]')!.textContent).toBe(
                'Sign-in does not work at this address, because browsers keep the sign-in cookies only over HTTPS. Open Magpie over HTTPS.',
            ),
        );
    });

    it('reports no unsaved changes after the initial load', () => {
        expect(reports).toEqual([]);
    });

    it('reports a draft on an edit and a clean state when the edit returns to the saved value', () => {
        const displayName = element.shadowRoot!.querySelector<HTMLInputElement>('[name=displayName]')!;

        fireEvent.input(displayName, { target: { value: 'Company sign-in' } });
        fireEvent.input(displayName, { target: { value: 'Authelia' } });

        expect(reports).toEqual([true, false]);
    });

    it('reports a clean state after a successful save', async () => {
        fireEvent.input(element.shadowRoot!.querySelector<HTMLInputElement>('[name=displayName]')!, {
            target: { value: 'Authelia SSO' },
        });
        settings = [
            { key: 'enabled', value: 'true' },
            { key: 'displayName', value: 'Authelia SSO' },
            { key: 'authority', value: 'https://auth.example.test' },
            { key: 'clientId', value: 'magpie' },
            { key: 'scopes', value: 'openid profile email groups' },
            { key: 'usernameClaim', value: 'preferred_username' },
            { key: 'emailClaim', value: 'email' },
            { key: 'roleClaim', value: 'groups' },
            { key: 'adminValues', value: 'magpie-admins' },
            { key: 'autoRegister', value: 'true' },
        ];

        fireEvent.submit(element.shadowRoot!.querySelector('form')!);

        await waitFor(() => expect(reports).toEqual([true, false]));
        expect(element.shadowRoot!.querySelector('[data-status]')!.textContent).toBe('Settings saved.');
    });

    it('keeps the draft reported when the save fails', async () => {
        saveError = new Error('The settings could not be saved.');
        fireEvent.input(element.shadowRoot!.querySelector<HTMLInputElement>('[name=displayName]')!, {
            target: { value: 'Company sign-in' },
        });

        fireEvent.submit(element.shadowRoot!.querySelector('form')!);

        await waitFor(() =>
            expect(element.shadowRoot!.querySelector('[data-status]')!.textContent).toBe(
                'The settings could not be saved.',
            ),
        );
        expect(reports).toEqual([true]);
        expect(element.shadowRoot!.querySelector<HTMLInputElement>('[name=displayName]')!.value).toBe(
            'Company sign-in',
        );
    });

    it('requires a reload before editing again when the save succeeds but the reload fails', async () => {
        reloadError = new Error('The settings could not be loaded.');
        fireEvent.click(element.shadowRoot!.querySelector<HTMLInputElement>('[name=enabled]')!);
        fireEvent.input(element.shadowRoot!.querySelector<HTMLInputElement>('[name=clientSecret]')!, {
            target: { value: 'new-secret' },
        });

        fireEvent.submit(element.shadowRoot!.querySelector('form')!);

        await waitFor(() =>
            expect(element.shadowRoot!.querySelector('[data-status]')!.textContent).toBe(
                'The settings could not be loaded.',
            ),
        );
        expect(element.shadowRoot!.querySelector('[data-status]')!.getAttribute('data-kind')).toBe('error');
        expect(element.shadowRoot!.querySelector<HTMLInputElement>('[name=enabled]')!.disabled).toBe(true);
        expect(element.shadowRoot!.querySelector<HTMLInputElement>('[name=clientSecret]')!.value).toBe('');
        expect(element.shadowRoot!.querySelector('button[type="submit"]')!.textContent).toBe('Retry');
        expect(reports).toEqual([true, false]);

        reloadError = null;
        settings = [{ key: 'enabled', value: 'false' }];
        fireEvent.submit(element.shadowRoot!.querySelector('form')!);
        await waitFor(() =>
            expect(element.shadowRoot!.querySelector<HTMLInputElement>('[name=enabled]')!.disabled).toBe(false),
        );
        expect(fetchSettings.mock.calls.filter(([, init]) => init?.method === 'PATCH')).toHaveLength(1);
        expect(element.shadowRoot!.querySelector<HTMLInputElement>('[name=enabled]')!.checked).toBe(false);
        fireEvent.click(element.shadowRoot!.querySelector<HTMLInputElement>('[name=enabled]')!);
        expect(reports).toEqual([true, false, true]);
    });

    it('reports a clean state when the editor is removed with a draft', () => {
        fireEvent.input(element.shadowRoot!.querySelector<HTMLInputElement>('[name=displayName]')!, {
            target: { value: 'Company sign-in' },
        });

        element.remove();

        expect(reports).toEqual([true, false]);
    });

    it.each([
        ['no stored settings', []],
        [
            'partly stored settings',
            [
                { key: 'enabled', value: 'false' },
                { key: 'authority', value: 'https://auth.example.test' },
            ],
        ],
    ])('treats the displayed values of %s as the clean baseline', async (_name, stored) => {
        element.remove();
        settings = stored;
        reports = [];
        element = document.createElement('magpie-openid-connect-settings');
        element.addEventListener('magpie-unsaved-changes', (event) =>
            reports.push((event as CustomEvent<{ dirty: boolean }>).detail.dirty),
        );
        element.setAttribute('data-magpie-extension-id', extensionId);
        element.setAttribute('data-magpie-api-base', '/api');
        document.body.append(element);
        await waitFor(() =>
            expect(element.shadowRoot!.querySelector<HTMLInputElement>('[name=scopes]')!.value).toBe(
                'openid profile email groups',
            ),
        );
        const scopes = element.shadowRoot!.querySelector<HTMLInputElement>('[name=scopes]')!;

        const untouched = [...reports];
        fireEvent.input(scopes, { target: { value: 'openid profile' } });
        fireEvent.input(scopes, { target: { value: 'openid profile email groups' } });

        expect(untouched).toEqual([]);
        expect(reports).toEqual([true, false]);
    });

    it('keeps the form read-only and saves nothing until the stored settings load', async () => {
        element.remove();
        loadError = new Error('The settings could not be loaded.');
        reports = [];
        element = document.createElement('magpie-openid-connect-settings');
        element.addEventListener('magpie-unsaved-changes', (event) =>
            reports.push((event as CustomEvent<{ dirty: boolean }>).detail.dirty),
        );
        element.setAttribute('data-magpie-extension-id', extensionId);
        element.setAttribute('data-magpie-api-base', '/api');
        document.body.append(element);
        await waitFor(() =>
            expect(element.shadowRoot!.querySelector('[data-status]')!.textContent).toBe(
                'The settings could not be loaded.',
            ),
        );

        const failedState = {
            emailDisabled: element.shadowRoot!.querySelector<HTMLInputElement>('[name=emailClaim]')!.disabled,
            button: element.shadowRoot!.querySelector('button[type="submit"]')!.textContent,
        };
        loadError = null;
        fireEvent.submit(element.shadowRoot!.querySelector('form')!);
        await waitFor(() =>
            expect(element.shadowRoot!.querySelector<HTMLInputElement>('[name=emailClaim]')!.disabled).toBe(false),
        );

        expect(failedState).toEqual({ emailDisabled: true, button: 'Retry' });
        expect(fetchSettings.mock.calls.filter(([, init]) => init?.method === 'PATCH')).toHaveLength(0);
        expect(element.shadowRoot!.querySelector<HTMLInputElement>('[name=emailClaim]')!.value).toBe('email');
        expect(element.shadowRoot!.querySelector('button[type="submit"]')!.textContent).toBe('Save Settings');
        expect(reports).toEqual([]);
    });

    it('keeps the loaded settings and baseline when the sign-in availability check fails', async () => {
        element.remove();
        signInsError = new Error('The login entries could not be read.');
        reports = [];
        element = document.createElement('magpie-openid-connect-settings');
        element.addEventListener('magpie-unsaved-changes', (event) =>
            reports.push((event as CustomEvent<{ dirty: boolean }>).detail.dirty),
        );
        element.setAttribute('data-magpie-extension-id', extensionId);
        element.setAttribute('data-magpie-api-base', '/api');
        document.body.append(element);
        await waitFor(() =>
            expect(element.shadowRoot!.querySelector('[data-status]')!.textContent).toBe(
                'Sign-in availability could not be checked. The login entries could not be read.',
            ),
        );

        const authority = element.shadowRoot!.querySelector<HTMLInputElement>('[name=authority]')!;
        const loadedValue = authority.value;
        fireEvent.input(authority, { target: { value: 'https://other.example.test' } });

        expect(loadedValue).toBe('https://auth.example.test');
        expect(authority.disabled).toBe(false);
        expect(reports).toEqual([true]);
    });
});
