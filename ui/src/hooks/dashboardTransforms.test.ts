import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';

import {
    calculateHealthCounts,
    mapDownloadState,
    mapDownloadStatusCounts,
    mapActiveDownloads,
    calculateContentCounts,
    mapRecentContent,
    mapRecentlyFulfilled,
    mapUpcomingContent,
} from './dashboardTransforms';
import type { ApiDownload, DownloadStatusValue } from './useDownloads';
import type { ApiContentHierarchyItem, ApiContentStats } from '@/types/content';
import type { ApiContentItemWithMetadata } from '@/lib/contentMapping';

function makeHealthItem(status: string, enabled = true) {
    return { enabled, status };
}

function makeDownload(overrides: Partial<ApiDownload> = {}): ApiDownload {
    return {
        id: 'dl-1',
        downloadClientId: 'dc-1',
        externalId: 'ext-1',
        title: 'Test Download',
        status: 'Downloading' as DownloadStatusValue,
        createdAt: '2025-01-01T00:00:00Z',
        ...overrides,
    };
}

function makeHierarchyItem(overrides: Partial<ApiContentHierarchyItem> = {}): ApiContentHierarchyItem {
    return {
        id: 'hi-1',
        metadataContainerId: 'mc-1',
        contentType: 'episodes',
        level: 'series',
        slug: 'test-item',
        name: 'Test Item',
        monitoring: null,
        effectiveMonitoring: 'Monitored',
        createdAt: '2025-01-01T00:00:00Z',
        ...overrides,
    };
}

function makeContentItemWithMetadata(overrides: Partial<ApiContentItemWithMetadata> = {}): ApiContentItemWithMetadata {
    return {
        id: 'ci-1',
        metadataContainerId: 'mc-1',
        contentType: 'episodes',
        level: 'series',
        slug: 'test-item',
        name: 'Test Item',
        monitoring: null,
        effectiveMonitoring: 'Monitored',
        createdAt: '2025-01-01T00:00:00Z',
        ...overrides,
    };
}

describe('calculateHealthCounts', () => {
    it('returns all zeros for empty array', () => {
        expect(calculateHealthCounts([])).toEqual({
            healthy: 0,
            unhealthy: 0,
            degraded: 0,
            stabilizing: 0,
            unknown: 0,
            stale: 0,
        });
    });

    it('counts healthy items', () => {
        const items = [makeHealthItem('Healthy'), makeHealthItem('Healthy')];
        expect(calculateHealthCounts(items)).toEqual({
            healthy: 2,
            unhealthy: 0,
            degraded: 0,
            stabilizing: 0,
            unknown: 0,
            stale: 0,
        });
    });

    it('counts unhealthy items', () => {
        const items = [makeHealthItem('Unhealthy')];
        expect(calculateHealthCounts(items)).toEqual({
            healthy: 0,
            unhealthy: 1,
            degraded: 0,
            stabilizing: 0,
            unknown: 0,
            stale: 0,
        });
    });

    it('counts degraded items', () => {
        const items = [makeHealthItem('Degraded')];
        expect(calculateHealthCounts(items)).toEqual({
            healthy: 0,
            unhealthy: 0,
            degraded: 1,
            stabilizing: 0,
            unknown: 0,
            stale: 0,
        });
    });

    it('counts stabilizing items', () => {
        const items = [makeHealthItem('Stabilizing')];
        expect(calculateHealthCounts(items)).toEqual({
            healthy: 0,
            unhealthy: 0,
            degraded: 0,
            stabilizing: 1,
            unknown: 0,
            stale: 0,
        });
    });

    it('counts stale items', () => {
        const items = [makeHealthItem('Stale')];
        expect(calculateHealthCounts(items)).toEqual({
            healthy: 0,
            unhealthy: 0,
            degraded: 0,
            stabilizing: 0,
            unknown: 0,
            stale: 1,
        });
    });

    it.each(['Unknown', 'Quarantined'])('counts %s status as unknown', (status) => {
        const items = [makeHealthItem(status)];
        expect(calculateHealthCounts(items)).toEqual({
            healthy: 0,
            unhealthy: 0,
            degraded: 0,
            stabilizing: 0,
            unknown: 1,
            stale: 0,
        });
    });

    it('skips disabled items', () => {
        const items = [makeHealthItem('Healthy', false), makeHealthItem('Unhealthy', false)];
        expect(calculateHealthCounts(items)).toEqual({
            healthy: 0,
            unhealthy: 0,
            degraded: 0,
            stabilizing: 0,
            unknown: 0,
            stale: 0,
        });
    });

    it('counts mixed statuses correctly', () => {
        const items = [
            makeHealthItem('Healthy'),
            makeHealthItem('Unhealthy'),
            makeHealthItem('Degraded'),
            makeHealthItem('Stabilizing'),
            makeHealthItem('Stale'),
            makeHealthItem('Unknown'),
            makeHealthItem('Healthy', false),
        ];
        expect(calculateHealthCounts(items)).toEqual({
            healthy: 1,
            unhealthy: 1,
            degraded: 1,
            stabilizing: 1,
            unknown: 1,
            stale: 1,
        });
    });

    it('normalizes lowercase and mixed-case status values before counting', () => {
        const items = [
            makeHealthItem('healthy'),
            makeHealthItem('unhealthy'),
            makeHealthItem('degraded'),
            makeHealthItem('dEgRaDeD'),
            makeHealthItem('stabilizing'),
            makeHealthItem('stale'),
            makeHealthItem('unknown'),
            makeHealthItem('not-a-status'),
        ];

        expect(calculateHealthCounts(items)).toEqual({
            healthy: 1,
            unhealthy: 1,
            degraded: 2,
            stabilizing: 1,
            unknown: 2,
            stale: 1,
        });
    });
});

describe('mapDownloadState', () => {
    it('maps Downloading to downloading', () => {
        expect(mapDownloadState('Downloading')).toBe('downloading');
    });

    it('maps Grabbed to queued', () => {
        expect(mapDownloadState('Grabbed')).toBe('queued');
    });

    it('maps Queued to queued', () => {
        expect(mapDownloadState('Queued')).toBe('queued');
    });

    it('maps Stalled to stalled', () => {
        expect(mapDownloadState('Stalled')).toBe('stalled');
    });

    it('maps Paused to paused', () => {
        expect(mapDownloadState('Paused')).toBe('paused');
    });

    it('maps Downloaded to null', () => {
        expect(mapDownloadState('Downloaded')).toBeNull();
    });
});

describe('mapDownloadStatusCounts', () => {
    it('returns zero counts when no statuses are present', () => {
        expect(mapDownloadStatusCounts({})).toEqual({ downloading: 0, queued: 0, paused: 0, stalled: 0 });
    });

    it('maps whole-queue status totals to dashboard states', () => {
        expect(
            mapDownloadStatusCounts({
                Grabbed: 2,
                Queued: 3,
                Downloading: 4,
                Paused: 5,
                Stalled: 6,
            }),
        ).toEqual({ downloading: 4, queued: 5, paused: 5, stalled: 6 });
    });
});

describe('mapActiveDownloads', () => {
    it('returns empty array for empty input', () => {
        expect(mapActiveDownloads([], 5)).toEqual([]);
    });

    it('includes paused downloads and filters out completed downloads', () => {
        const downloads = [
            makeDownload({ id: 'd1', status: 'Paused' }),
            makeDownload({ id: 'd2', status: 'Downloaded' }),
        ];
        expect(mapActiveDownloads(downloads, 5)).toEqual([
            {
                id: 'd1',
                title: 'Test Download',
                progress: 0,
                state: 'paused',
            },
        ]);
    });

    it('maps active downloads with correct shape', () => {
        const downloads = [
            makeDownload({
                id: 'd1',
                title: 'My File',
                contentMetadataTitle: 'Pilot',
                contentHierarchyItemId: 'episode-1',
                contentHierarchyParentId: 'season-1',
                status: 'Downloading',
            }),
        ];
        const result = mapActiveDownloads(downloads, 5);

        expect(result).toHaveLength(1);
        expect(result[0]).toEqual({
            id: 'd1',
            contentId: 'episode-1',
            parentId: 'season-1',
            title: 'Pilot',
            progress: 0,
            state: 'downloading',
        });
    });

    it('respects limit parameter', () => {
        const downloads = [
            makeDownload({ id: 'd1', status: 'Downloading' }),
            makeDownload({ id: 'd2', status: 'Grabbed' }),
            makeDownload({ id: 'd3', status: 'Stalled' }),
        ];
        const result = mapActiveDownloads(downloads, 2);
        expect(result).toHaveLength(2);
    });

    it('carries live progress through to the dashboard widget', () => {
        const downloads = [
            makeDownload({ id: 'd1', status: 'Downloading', progress: 88 }),
            makeDownload({ id: 'd2', status: 'Stalled', progress: 26 }),
        ];
        const result = mapActiveDownloads(downloads, 5);
        expect(result.map((d) => d.progress)).toEqual([88, 26]);
    });

    it('falls back to 0 when progress is null', () => {
        const downloads = [makeDownload({ id: 'd1', status: 'Downloading', progress: null })];
        expect(mapActiveDownloads(downloads, 5)[0].progress).toBe(0);
    });
});

describe('calculateContentCounts', () => {
    it('passes through aggregate counts from the stats endpoint', () => {
        const stats: ApiContentStats = {
            total: 100,
            missing: 25,
            upgradable: 10,
            fulfilled: 60,
            fulfilledExternally: 5,
            partial: 8,
        };

        expect(calculateContentCounts(stats)).toEqual({
            total: 100,
            missing: 25,
            upgradable: 10,
            fulfilled: 60,
        });
    });

    it('handles an empty library', () => {
        const stats: ApiContentStats = {
            total: 0,
            missing: 0,
            upgradable: 0,
            fulfilled: 0,
            fulfilledExternally: 0,
            partial: 0,
        };

        expect(calculateContentCounts(stats)).toEqual({
            total: 0,
            missing: 0,
            upgradable: 0,
            fulfilled: 0,
        });
    });
});

describe('mapRecentContent', () => {
    afterEach(() => {
        vi.useRealTimers();
    });

    it('returns empty array for empty input', () => {
        expect(mapRecentContent([], 5)).toEqual([]);
    });

    it('maps hierarchy items to recent content', () => {
        vi.useFakeTimers();
        vi.setSystemTime(new Date('2025-01-01T01:00:00Z'));

        const items = [
            makeHierarchyItem({
                id: 'h1',
                parentId: 'root-1',
                name: 'My Show',
                createdAt: '2025-01-01T00:00:00Z',
                contentItem: { id: 'c1', contentHierarchyItemId: 'h1', fulfillment: 'Fulfilled', createdAt: '' },
            }),
        ];

        const result = mapRecentContent(items, 5);
        expect(result).toHaveLength(1);
        expect(result[0].id).toBe('h1');
        expect(result[0].parentId).toBe('root-1');
        expect(result[0].title).toBe('My Show');
        expect(result[0].fulfillment).toBe('fulfilled');
        expect(result[0].timestamp).toBe('1h ago');
    });

    it('uses metadata title when available', () => {
        vi.useFakeTimers();
        vi.setSystemTime(new Date('2025-01-01T01:00:00Z'));

        const items = [
            makeHierarchyItem({
                name: 'Fallback Name',
                metadataContainer: {
                    id: 'mc-1',
                    contributions: [{ ordinal: 0, title: 'Metadata Title' }],
                },
            }),
        ];

        const result = mapRecentContent(items, 5);
        expect(result[0].title).toBe('Metadata Title');
    });

    it('MapRecentContent_CarriesThePublishDate_WhenTheMetadataHasOne', () => {
        // Arrange
        const items = [
            makeHierarchyItem({
                metadataContainer: {
                    id: 'mc-1',
                    contributions: [{ ordinal: 0, publishDate: '2099-01-01', publishDatePrecision: 'Day' }],
                },
            }),
        ];

        // Act
        const result = mapRecentContent(items, 5);

        // Assert
        expect(result[0].publishDate).toBe('2099-01-01');
        expect(result[0].publishDatePrecision).toBe('Day');
    });

    it('sets fulfillment to missing when no contentItem', () => {
        vi.useFakeTimers();
        vi.setSystemTime(new Date('2025-01-01T01:00:00Z'));

        const items = [makeHierarchyItem()];
        const result = mapRecentContent(items, 5);
        expect(result[0].fulfillment).toBe('missing');
    });

    it('respects limit parameter', () => {
        vi.useFakeTimers();
        vi.setSystemTime(new Date('2025-01-01T01:00:00Z'));

        const items = [makeHierarchyItem({ id: '1' }), makeHierarchyItem({ id: '2' }), makeHierarchyItem({ id: '3' })];
        expect(mapRecentContent(items, 2)).toHaveLength(2);
    });
});

describe('mapRecentlyFulfilled', () => {
    beforeEach(() => {
        vi.stubEnv('TZ', 'America/Los_Angeles');
        vi.useFakeTimers();
        vi.setSystemTime(new Date('2025-01-08T20:00:00Z'));
    });

    afterEach(() => {
        vi.useRealTimers();
        vi.unstubAllEnvs();
    });

    it('MapRecentlyFulfilled_CountsFromLocalMidnight_WhenItemsSpanLocalDayBoundaries', () => {
        // Arrange
        const items = [
            makeHierarchyItem({
                id: 'h1',
                contentItem: {
                    id: 'c1',
                    contentHierarchyItemId: 'h1',
                    fulfillment: 'Fulfilled',
                    fulfilledAt: '2025-01-08T09:00:00',
                    createdAt: '',
                },
            }),
            makeHierarchyItem({
                id: 'h2',
                contentItem: {
                    id: 'c2',
                    contentHierarchyItemId: 'h2',
                    fulfillment: 'Upgradable',
                    fulfilledAt: '2025-01-08T07:00:00Z',
                    createdAt: '',
                },
            }),
            makeHierarchyItem({
                id: 'h3',
                contentItem: {
                    id: 'c3',
                    contentHierarchyItemId: 'h3',
                    fulfillment: 'Fulfilled',
                    fulfilledAt: '2025-01-02T09:00:00Z',
                    createdAt: '',
                },
            }),
            makeHierarchyItem({
                id: 'h4',
                contentItem: {
                    id: 'c4',
                    contentHierarchyItemId: 'h4',
                    fulfillment: 'Fulfilled',
                    fulfilledAt: '2025-01-02T07:00:00Z',
                    createdAt: '',
                },
            }),
            makeHierarchyItem({
                id: 'h5',
                contentItem: { id: 'c5', contentHierarchyItemId: 'h5', fulfillment: 'Fulfilled', createdAt: '' },
            }),
        ];

        // Act
        const result = mapRecentlyFulfilled(items, 5, Date.parse('2025-01-08T20:00:00Z'));

        // Assert
        expect(result.today).toBe(1);
        expect(result.thisWeek).toBe(3);
        expect(result.items.map((item) => item.id)).toEqual(['h1', 'h2', 'h3', 'h4', 'h5']);
    });

    it('MapRecentlyFulfilled_ShowsTheFulfilledTime_WhenMappingRecentItems', () => {
        // Arrange
        const items = [
            makeHierarchyItem({
                id: 'h1',
                createdAt: '2024-06-01T00:00:00Z',
                contentItem: {
                    id: 'c1',
                    contentHierarchyItemId: 'h1',
                    fulfillment: 'Upgradable',
                    fulfilledAt: '2025-01-08T19:00:00Z',
                    createdAt: '',
                },
            }),
            makeHierarchyItem({ id: 'h2' }),
        ];

        // Act
        const result = mapRecentlyFulfilled(items, 1, Date.parse('2025-01-08T20:00:00Z'));

        // Assert
        expect(result.items).toHaveLength(1);
        expect(result.items[0].timestamp).toBe('1h ago');
        expect(result.items[0].fulfillment).toBe('upgradable');
    });

    it('MapRecentlyFulfilled_ShowsAnUnknownTime_WhenTheFulfilledDateIsMissing', () => {
        // Arrange
        const items = [
            makeHierarchyItem({
                id: 'h1',
                contentItem: { id: 'c1', contentHierarchyItemId: 'h1', fulfillment: 'Fulfilled', createdAt: '' },
            }),
        ];

        // Act
        const result = mapRecentlyFulfilled(items, 7, Date.parse('2025-01-08T20:00:00Z'));

        // Assert
        expect(result.items[0].timestamp).toBe('Unknown');
    });

    it('MapRecentlyFulfilled_SkipsAnItem_WhenItsChildIsInTheList', () => {
        // Arrange
        const items = [
            makeHierarchyItem({
                id: 'series',
                contentItem: {
                    id: 'c1',
                    contentHierarchyItemId: 'series',
                    fulfillment: 'Fulfilled',
                    fulfilledAt: '2025-01-08T19:00:00Z',
                    createdAt: '',
                },
            }),
            makeHierarchyItem({
                id: 'season',
                parentId: 'series',
                contentItem: {
                    id: 'c2',
                    contentHierarchyItemId: 'season',
                    fulfillment: 'Fulfilled',
                    fulfilledAt: '2025-01-08T19:00:00Z',
                    createdAt: '',
                },
            }),
            makeHierarchyItem({
                id: 'episode',
                parentId: 'season',
                contentItem: {
                    id: 'c3',
                    contentHierarchyItemId: 'episode',
                    fulfillment: 'Fulfilled',
                    fulfilledAt: '2025-01-08T19:00:00Z',
                    createdAt: '',
                },
            }),
            makeHierarchyItem({
                id: 'movie',
                contentItem: {
                    id: 'c4',
                    contentHierarchyItemId: 'movie',
                    fulfillment: 'Upgradable',
                    fulfilledAt: '2025-01-08T18:00:00Z',
                    createdAt: '',
                },
            }),
        ];

        // Act
        const result = mapRecentlyFulfilled(items, 7, Date.parse('2025-01-08T20:00:00Z'));

        // Assert
        expect(result.today).toBe(2);
        expect(result.thisWeek).toBe(2);
        expect(result.items.map((item) => item.id)).toEqual(['episode', 'movie']);
    });
});

describe('mapUpcomingContent', () => {
    beforeEach(() => {
        vi.useFakeTimers();
        vi.setSystemTime(new Date('2025-06-01T12:00:00Z'));
    });

    afterEach(() => {
        vi.useRealTimers();
    });

    function withPublishDate(date: string, overrides: Partial<ApiContentItemWithMetadata> = {}) {
        return makeContentItemWithMetadata({
            metadataContainer: { id: 'mc-1', contributions: [{ ordinal: 0, publishDate: date }] },
            ...overrides,
        });
    }

    it('returns empty array for empty input', () => {
        expect(mapUpcomingContent([])).toEqual([]);
    });

    it('maps future-dated content items to upcoming items', () => {
        // Arrange
        const items = [
            withPublishDate('2025-06-15', {
                id: 'ci-1',
                parentId: 'season-1',
                name: 'Upcoming Episode',
                contentType: 'episodes',
                monitoring: 'Unmonitored',
                effectiveMonitoring: 'Unmonitored',
            }),
        ];

        // Act
        const result = mapUpcomingContent(items);

        // Assert
        expect(result).toHaveLength(1);
        expect(result[0].id).toBe('upcoming-ci-1');
        expect(result[0].contentId).toBe('ci-1');
        expect(result[0].parentId).toBe('season-1');
        expect(result[0].title).toBe('Upcoming Episode');
        expect(result[0].contentType).toBe('episodes');
        expect(result[0].fulfillment).toBe('missing');
        expect(result[0].effectiveMonitoring).toBe('Unmonitored');
    });

    it('uses metadata title when available', () => {
        const items = [
            makeContentItemWithMetadata({
                name: 'Fallback',
                metadataContainer: {
                    id: 'mc-1',
                    contributions: [{ ordinal: 0, title: 'From Metadata', publishDate: '2025-06-15' }],
                },
            }),
        ];

        const result = mapUpcomingContent(items);
        expect(result[0].title).toBe('From Metadata');
    });

    it('MapUpcomingContent_CarriesThePublishDatePrecision_WhenTheMetadataHasOne', () => {
        // Arrange
        const items = [
            makeContentItemWithMetadata({
                metadataContainer: {
                    id: 'mc-1',
                    contributions: [
                        { ordinal: 0, publishDate: '2025-06-15T20:00:00Z', publishDatePrecision: 'Instant' },
                    ],
                },
            }),
        ];

        // Act
        const result = mapUpcomingContent(items);

        // Assert
        expect(result[0].datePrecision).toBe('Instant');
    });

    it('uses publish date from metadata as the date', () => {
        const result = mapUpcomingContent([withPublishDate('2025-06-15')]);
        expect(result[0].date).toBe('2025-06-15');
    });

    it('drops items without a publish date', () => {
        const result = mapUpcomingContent([makeContentItemWithMetadata()]);
        expect(result).toEqual([]);
    });

    it('drops already-released items so they are not shown as upcoming', () => {
        const result = mapUpcomingContent([withPublishDate('2003-06-06')]);
        expect(result).toEqual([]);
    });

    it('keeps an item dated exactly today', () => {
        const result = mapUpcomingContent([withPublishDate('2025-06-01')]);
        expect(result).toHaveLength(1);
    });
});

describe('mapUpcomingContent across a local day boundary', () => {
    beforeEach(() => {
        vi.stubEnv('TZ', 'America/Los_Angeles');
        vi.useFakeTimers();
        vi.setSystemTime(new Date('2025-06-02T03:00:00Z'));
    });

    afterEach(() => {
        vi.useRealTimers();
        vi.unstubAllEnvs();
    });

    it('keeps an item dated the current local day when UTC has already rolled over', () => {
        const result = mapUpcomingContent([
            makeContentItemWithMetadata({
                metadataContainer: { id: 'mc-1', contributions: [{ ordinal: 0, publishDate: '2025-06-01' }] },
            }),
        ]);

        expect(result).toHaveLength(1);
        expect(result[0].date).toBe('2025-06-01');
    });

    it('drops an item dated the previous local day when UTC has already rolled over', () => {
        const result = mapUpcomingContent([
            makeContentItemWithMetadata({
                metadataContainer: { id: 'mc-1', contributions: [{ ordinal: 0, publishDate: '2025-05-31' }] },
            }),
        ]);

        expect(result).toEqual([]);
    });

    it('keeps an item whose offsetless midnight publish date is the current local day', () => {
        const result = mapUpcomingContent([
            makeContentItemWithMetadata({
                metadataContainer: {
                    id: 'mc-1',
                    contributions: [{ ordinal: 0, publishDate: '2025-06-01T00:00:00.0000000' }],
                },
            }),
        ]);

        expect(result).toHaveLength(1);
    });

    it('drops an item whose zoned publish timestamp falls on the previous local day', () => {
        const result = mapUpcomingContent([
            makeContentItemWithMetadata({
                metadataContainer: {
                    id: 'mc-1',
                    contributions: [{ ordinal: 0, publishDate: '2025-06-01T02:00:00Z' }],
                },
            }),
        ]);

        expect(result).toEqual([]);
    });
});

describe('mapUpcomingContent east of UTC', () => {
    beforeEach(() => {
        vi.stubEnv('TZ', 'Asia/Tokyo');
        vi.useFakeTimers();
        vi.setSystemTime(new Date('2025-06-01T01:00:00Z'));
    });

    afterEach(() => {
        vi.useRealTimers();
        vi.unstubAllEnvs();
    });

    it('keeps an item whose offsetless midnight publish date is the current local day', () => {
        const result = mapUpcomingContent([
            makeContentItemWithMetadata({
                metadataContainer: {
                    id: 'mc-1',
                    contributions: [{ ordinal: 0, publishDate: '2025-06-01T00:00:00.0000000' }],
                },
            }),
        ]);

        expect(result).toHaveLength(1);
        expect(result[0].date).toBe('2025-06-01T00:00:00.0000000');
    });

    it('drops an item whose offsetless midnight publish date is the previous local day', () => {
        const result = mapUpcomingContent([
            makeContentItemWithMetadata({
                metadataContainer: {
                    id: 'mc-1',
                    contributions: [{ ordinal: 0, publishDate: '2025-05-31T00:00:00.0000000' }],
                },
            }),
        ]);

        expect(result).toEqual([]);
    });

    it('keeps an item whose zoned publish timestamp falls on the next local day', () => {
        const result = mapUpcomingContent([
            makeContentItemWithMetadata({
                metadataContainer: {
                    id: 'mc-1',
                    contributions: [{ ordinal: 0, publishDate: '2025-06-01T23:00:00Z' }],
                },
            }),
        ]);

        expect(result).toHaveLength(1);
    });

    it('keeps an item dated the current local day as a bare date', () => {
        const result = mapUpcomingContent([
            makeContentItemWithMetadata({
                metadataContainer: { id: 'mc-1', contributions: [{ ordinal: 0, publishDate: '2025-06-01' }] },
            }),
        ]);

        expect(result).toHaveLength(1);
    });
});
