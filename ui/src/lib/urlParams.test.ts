import { describe, expect, it } from 'vitest';

import { mapStatusParam } from './urlParams';

describe('mapStatusParam', () => {
    it.each(['Unknown', 'Healthy', 'Unhealthy', 'Stale', 'Degraded', 'Stabilizing', 'Quarantined'])(
        'keeps the %s status',
        (status) => {
            expect(mapStatusParam(status)).toBe(status);
        },
    );

    it('drops an unknown value', () => {
        expect(mapStatusParam('bogus')).toBe('');
    });
});
