import { fireEvent, waitFor } from '@testing-library/react';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';

import source from '../../../src/Magpie.Extensions.Ldap/Assets/ldap-settings.js?raw';
import template from '../../../src/Magpie.Extensions.Wikidata/Assets/metadata-settings.html?raw';

const fetchSettings = vi.fn();
const schema = [
    { key: 'enabled', displayName: 'Enable LDAP sign-in', type: 'Boolean', defaultValue: 'false' },
    { key: 'host', displayName: 'LDAP host', type: 'String' },
    { key: 'bindPassword', displayName: 'Bind password', type: 'String', secret: true },
    { key: 'userFilter', displayName: 'User filter', type: 'String', defaultValue: '(objectClass=person)' },
    { key: 'viewerFilter', displayName: 'Viewer binding', type: 'String' },
    { key: 'requesterFilter', displayName: 'Requester binding', type: 'String' },
    { key: 'managerFilter', displayName: 'Manager binding', type: 'String' },
    { key: 'adminFilter', displayName: 'Admin binding', type: 'String' },
];
const response = {
    schema,
    schemaResolved: true,
    settings: [
        { key: 'host', value: 'ldap.example.test' },
        { key: 'enabled', value: '1' },
    ],
    secretSettings: { bindPassword: { isSet: true } },
};
let element: HTMLElement;

describe('LDAP extension settings', () => {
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
        fetchSettings.mockReset();
        fetchSettings.mockResolvedValue({ json: () => Promise.resolve(response) });
        element = document.createElement('magpie-ldap-settings');
        element.setAttribute('data-magpie-extension-id', '42481c61-ea02-4b58-a854-c5d4f28db010');
        element.setAttribute('data-magpie-role', 'Admin');
        element.setAttribute('data-magpie-api-base', '/api');
        document.body.append(element);
        await waitFor(() => expect(element.shadowRoot!.querySelector('[name=adminFilter]')).not.toBeNull());
    });

    afterEach(() => {
        element.remove();
    });

    it('renders separate role bindings and a masked saved secret', () => {
        const root = element.shadowRoot!;
        expect(root.querySelector('[name=viewerFilter]')).toBeInTheDocument();
        expect(root.querySelector('[name=requesterFilter]')).toBeInTheDocument();
        expect(root.querySelector('[name=managerFilter]')).toBeInTheDocument();
        expect(root.querySelector('[name=adminFilter]')).toBeInTheDocument();
        const password = root.querySelector<HTMLInputElement>('[name=bindPassword]')!;
        expect(password.type).toBe('password');
        expect(password.value).toBe('');
        expect(password.placeholder).toBe('Saved password');
        expect(root.querySelector<HTMLInputElement>('[name=enabled]')!.checked).toBe(true);
    });

    it('preserves the saved password when saving another field', async () => {
        const root = element.shadowRoot!;
        fireEvent.input(root.querySelector('[name=adminFilter]')!, {
            target: { value: '(memberOf=cn=admins,dc=example,dc=test)' },
        });
        fireEvent.submit(root.querySelector('form')!);

        await waitFor(() =>
            expect(fetchSettings).toHaveBeenCalledWith(
                '/ldap/settings',
                expect.objectContaining({
                    method: 'PATCH',
                    body: {
                        settings: {
                            add: { adminFilter: '(memberOf=cn=admins,dc=example,dc=test)' },
                            update: {},
                            remove: [],
                        },
                    },
                }),
            ),
        );
        const request = fetchSettings.mock.calls.find((call) => call[1]?.method === 'PATCH')![1];
        expect(request.body.settings.add).not.toHaveProperty('bindPassword');
        expect(request.body.settings.update).not.toHaveProperty('bindPassword');
    });

    it('shows why sign-in cannot work after saving', async () => {
        const root = element.shadowRoot!;
        fetchSettings.mockResolvedValueOnce({
            json: () => Promise.resolve({ problem: 'The LDAP port must be a number from 1 to 65535.' }),
        });
        fireEvent.input(root.querySelector('[name=host]')!, { target: { value: 'other.example.test' } });
        fireEvent.submit(root.querySelector('form')!);

        await waitFor(() =>
            expect(root.querySelector('[data-status]')).toHaveTextContent(
                'Settings saved. The LDAP port must be a number from 1 to 65535.',
            ),
        );
    });

    it('sends explicit secret removal when the saved password is cleared', async () => {
        const root = element.shadowRoot!;
        fireEvent.click(root.querySelector('[aria-label="Clear saved bind password"]')!);
        fireEvent.submit(root.querySelector('form')!);

        await waitFor(() => expect(fetchSettings.mock.calls.some((call) => call[1]?.method === 'PATCH')).toBe(true));
        const request = fetchSettings.mock.calls.find((call) => call[1]?.method === 'PATCH')![1];
        expect(request.body.settings.remove).toEqual(['bindPassword']);
    });

    it('tests candidate settings with an unmodified password', async () => {
        const root = element.shadowRoot!;
        fetchSettings.mockResolvedValueOnce({ json: () => Promise.resolve({ success: true, message: 'Connected.' }) });
        fireEvent.input(root.querySelector('[name=bindPassword]')!, { target: { value: ' password with spaces ' } });
        fireEvent.click(root.querySelector('.actions button[type=button]')!);

        await waitFor(() => expect(root.querySelector('[data-status]')).toHaveTextContent('Connected.'));
        expect(fetchSettings).toHaveBeenLastCalledWith(
            '/settings/groups/42481c61-ea02-4b58-a854-c5d4f28db010/magpie.ldap/test',
            expect.objectContaining({
                method: 'POST',
                body: { settings: expect.objectContaining({ bindPassword: ' password with spaces ' }) },
            }),
        );
    });

    it('prevents writes when the current user loses administrator access', async () => {
        element.setAttribute('data-magpie-role', 'Viewer');
        fireEvent.submit(element.shadowRoot!.querySelector('form')!);

        expect(element.shadowRoot!.querySelector('button[type=submit]')).toBeDisabled();
        expect(fetchSettings).toHaveBeenCalledTimes(1);
    });
});
