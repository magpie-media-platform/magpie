import { stripBlankRows } from '@/hooks/useFormDirty';

import type { ExclusionDraft } from './RulesEditor';
import { isBlankCriterion } from './criteriaEditorUtils';

export const INCOMPLETE_EXCLUSION =
    'Each exclusion needs at least one complete criterion. Fill in or remove unfinished rows.';

export function hasIncompleteExclusion(exclusions: readonly ExclusionDraft[]): boolean {
    return exclusions.some(({ criteria }) => criteria.length === 0 || criteria.some(isBlankCriterion));
}

function isBlankExclusion(exclusion: ExclusionDraft): boolean {
    return exclusion.name.trim() === '' && exclusion.criteria.every(isBlankCriterion);
}

export function normalizeExclusions(exclusions: readonly ExclusionDraft[]): ExclusionDraft[] {
    return stripBlankRows(exclusions, isBlankExclusion).map((exclusion) => ({
        ...exclusion,
        criteria: stripBlankRows(exclusion.criteria, isBlankCriterion),
    }));
}
