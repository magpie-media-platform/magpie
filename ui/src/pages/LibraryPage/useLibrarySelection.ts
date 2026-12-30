import { useEffect, useMemo, useRef, useState } from 'react';

import { useBulkSelection } from '@/hooks/useBulkSelection';
import { type ContentListItem } from '@/types';

interface UseLibrarySelectionArgs {
    pageRowIds: string[];
    totalItems: number;
    contentItems: ContentListItem[];
    resetKey: string;
}

export function useLibrarySelection({ pageRowIds, totalItems, contentItems, resetKey }: UseLibrarySelectionArgs) {
    const selection = useBulkSelection({ pageRowIds, totalCount: totalItems, resetKey });

    const selectedRecords = useMemo(
        () => contentItems.filter((item) => selection.isRowChecked(item.id)),
        [contentItems, selection],
    );

    const selectedTypes = useRef(new Map<string, string>());
    const [selectedContentType, setSelectedContentType] = useState<string>();
    useEffect(() => {
        const types = new Map(selectedRecords.map((item) => [item.id, item.contentType]));
        for (const id of selection.selectedIds) {
            const previous = selectedTypes.current.get(id);
            if (previous && !types.has(id)) {
                types.set(id, previous);
            }
        }
        selectedTypes.current = types;
        const unique = new Set(types.values());
        const known = selection.allPages || types.size === selection.selectedCount;
        setSelectedContentType(known && unique.size === 1 ? unique.values().next().value : undefined);
    }, [selectedRecords, selection.selectedIds, selection.allPages, selection.selectedCount]);

    const selectedItems = useMemo(
        () =>
            selectedRecords.map((item) => ({
                id: item.id,
                parentId: item.parentId,
                title: item.title,
                tags: item.tags,
            })),
        [selectedRecords],
    );

    return {
        selection,
        selectedItems,
        selectedContentType,
    };
}
