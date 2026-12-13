import { createContext, useContext, useEffect, useMemo, useRef, useState, type ReactNode, type RefObject } from 'react';
import { useBlocker } from 'react-router-dom';

import { UnsavedChangesDialog } from '@/components/ui/UnsavedChangesDialog';

interface UnsavedChangesRegistry {
    register: (key: symbol) => void;
    unregister: (key: symbol) => void;
}

const UnsavedChangesGuardContext = createContext<UnsavedChangesRegistry>({
    register: () => {},
    unregister: () => {},
});

const UnsavedChangesStateContext = createContext<boolean>(false);

export function UnsavedChangesGuardProvider({ children }: { children: ReactNode }) {
    const keysRef = useRef<Set<symbol>>(new Set());
    const [hasUnsavedChanges, setHasUnsavedChanges] = useState(false);

    const registry = useMemo<UnsavedChangesRegistry>(
        () => ({
            register: (key) => {
                keysRef.current.add(key);
                setHasUnsavedChanges(keysRef.current.size > 0);
            },
            unregister: (key) => {
                keysRef.current.delete(key);
                setHasUnsavedChanges(keysRef.current.size > 0);
            },
        }),
        [],
    );

    return (
        <UnsavedChangesGuardContext.Provider value={registry}>
            <UnsavedChangesStateContext.Provider value={hasUnsavedChanges}>
                {children}
            </UnsavedChangesStateContext.Provider>
        </UnsavedChangesGuardContext.Provider>
    );
}

export function UnsavedChangesBlocker() {
    const hasUnsavedChanges = useContext(UnsavedChangesStateContext);
    const blocker = useBlocker(hasUnsavedChanges);

    return (
        <UnsavedChangesDialog
            open={blocker.state === 'blocked'}
            onDiscard={() => blocker.proceed?.()}
            onCancel={() => blocker.reset?.()}
        />
    );
}

export function useUnsavedChangesGuard(active: boolean): void {
    const { register, unregister } = useContext(UnsavedChangesGuardContext);

    useEffect(() => {
        if (!active) {
            return;
        }

        const key = Symbol('unsaved-changes-guard');
        register(key);

        const handleBeforeUnload = (e: BeforeUnloadEvent) => {
            e.preventDefault();
        };

        window.addEventListener('beforeunload', handleBeforeUnload);

        return () => {
            window.removeEventListener('beforeunload', handleBeforeUnload);
            unregister(key);
        };
    }, [active, register, unregister]);
}

/**
 * Guards navigation while an extension element inside the container reports unsaved changes with the
 * `magpie-unsaved-changes` event. The reports reset when the container unmounts or the reset key changes.
 */
export function useReportedUnsavedChangesGuard(containerRef: RefObject<HTMLElement | null>, resetKey: unknown): void {
    const [hasUnsavedChanges, setHasUnsavedChanges] = useState(false);
    useEffect(() => {
        const container = containerRef.current;
        if (!container) {
            return;
        }
        const dirtyElements = new Set<EventTarget>();
        const handleUnsavedChanges = (event: Event) => {
            if (!event.target) {
                return;
            }
            if ((event as CustomEvent<{ dirty?: boolean }>).detail?.dirty === true) {
                dirtyElements.add(event.target);
            } else {
                dirtyElements.delete(event.target);
            }
            setHasUnsavedChanges(dirtyElements.size > 0);
        };
        container.addEventListener('magpie-unsaved-changes', handleUnsavedChanges);
        return () => {
            container.removeEventListener('magpie-unsaved-changes', handleUnsavedChanges);
            setHasUnsavedChanges(false);
        };
    }, [containerRef, resetKey]);
    useUnsavedChangesGuard(hasUnsavedChanges);
}
