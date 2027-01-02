import type { Criterion } from './CriteriaEditor';
import { isSetOperator, isUnaryOperator } from './criterionOperators';

export function criterionSetValues(criterion: Criterion): string[] {
    if (criterion.storedSetValues?.join(', ') === criterion.value) {
        return criterion.storedSetValues;
    }
    return criterion.value
        .split(',')
        .map((part) => part.trim())
        .filter((part) => part !== '');
}

export function isBlankCriterion(criterion: Criterion): boolean {
    if (isUnaryOperator(criterion.operator)) {
        return false;
    }
    return isSetOperator(criterion.operator)
        ? criterionSetValues(criterion).length === 0
        : criterion.value.trim() === '';
}

export function hasBlankField(criterion: Criterion): boolean {
    return criterion.field.trim() === '';
}
