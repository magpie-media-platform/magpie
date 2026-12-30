import type { PropertyCriterion } from '@/lib/eventContextCriteria';

const OPERATOR_TEXT: Record<string, string> = {
    equals: 'is',
    notequals: 'is not',
    in: 'is one of',
    notin: 'is none of',
    isnull: 'is empty',
    isnotnull: 'is not empty',
    containsstring: 'contains',
    notcontainsstring: 'does not contain',
    startswithstring: 'starts with',
    notstartswithstring: 'does not start with',
    endswithstring: 'ends with',
    notendswithstring: 'does not end with',
    containsword: 'contains the word',
};

export function canEditAsPattern(eventName: PropertyCriterion<string>): boolean {
    return eventName.operator?.toLowerCase() === 'regex';
}

export function omitBlankPattern(
    eventName: PropertyCriterion<string> | undefined,
): PropertyCriterion<string> | undefined {
    return eventName && canEditAsPattern(eventName) && !eventName.value && !eventName.negate ? undefined : eventName;
}

export function describeEventName(eventName: PropertyCriterion<string> | undefined): string {
    if (!eventName) {
        return '';
    }

    const operator = eventName.operator ?? 'Equals';
    const operand = eventName.values?.length ? eventName.values.join(', ') : (eventName.value ?? '');
    const text = canEditAsPattern(eventName)
        ? operand
        : `${OPERATOR_TEXT[operator.toLowerCase()] ?? operator} ${operand}`.trim();
    return eventName.negate ? `not: ${text}` : text;
}
