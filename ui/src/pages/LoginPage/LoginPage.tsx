import { useCallback, useEffect, useRef, useState, type SubmitEvent, type ReactNode } from 'react';
import { Navigate, useLocation, useNavigate } from 'react-router-dom';
import { SignInIcon } from '@phosphor-icons/react';
import { useQuery } from '@tanstack/react-query';

import { Button } from '@/components/ui/Button';
import { Input } from '@/components/ui/Input';
import { Label } from '@/components/ui/Label';
import { Logo } from '@/components/ui/Logo';
import { useAuth } from '@/auth';
import { useDocumentTitle } from '@/hooks/useDocumentTitle';
import { useInstanceName } from '@/hooks/useInstanceName';
import { isApiError } from '@/lib/api';
import { getExternalSignInUrl, listExternalSignIns } from '@/lib/authApi';
import { RouteLoadingState } from '@/router/RouteLoadingState';

import './LoginPage.css';

interface LoginFromLocation {
    pathname?: string;

    search?: string;

    hash?: string;
}

interface LoginLocationState {
    from?: LoginFromLocation;
}

function getErrorMessage(error: unknown): string {
    if (isApiError(error)) {
        if (error.status === 401 || error.status === 403) {
            return 'Invalid username or password.';
        }
        return error.message || 'Sign in failed. Please try again.';
    }

    if (error instanceof Error && error.message) {
        return error.message;
    }

    return 'Sign in failed. Please try again.';
}

function getRedirectTarget(from?: LoginFromLocation): string {
    const pathname = from?.pathname || '/';
    return `${pathname}${from?.search ?? ''}${from?.hash ?? ''}`;
}

function isControlCharacter(character: string): boolean {
    const code = character.charCodeAt(0);
    return code < 0x20 || (code >= 0x7f && code <= 0x9f);
}

// URL parsers remove tabs and line breaks, so "/\t/host" would become the off-site path "//host".
function isLocalPath(path: string | null): path is string {
    return (
        path !== null &&
        path.startsWith('/') &&
        path[1] !== '/' &&
        path[1] !== '\\' &&
        !Array.from(path).some(isControlCharacter)
    );
}

const externalSignInError = 'Sign in with the identity provider failed. Please try again.';

export function LoginPage(): ReactNode {
    useDocumentTitle('Sign In');
    const instanceName = useInstanceName();

    const { isAuthenticated, isLoading, login, completeExternalSignIn } = useAuth();
    const navigate = useNavigate();
    const location = useLocation();

    const state = (location.state as LoginLocationState | null) ?? null;
    const query = new URLSearchParams(location.search);
    const externalSignIn = query.get('externalSignIn');
    const returnUrl = query.get('returnUrl');
    const fromPath = isLocalPath(returnUrl) ? returnUrl : getRedirectTarget(state?.from);

    const [username, setUsername] = useState('');
    const [password, setPassword] = useState('');
    const [error, setError] = useState<string | null>(externalSignIn === 'failed' ? externalSignInError : null);
    const [isSubmitting, setIsSubmitting] = useState(false);
    const [isCompleting, setIsCompleting] = useState(externalSignIn === 'complete');
    const completionStarted = useRef(false);

    const signIns = useQuery({
        queryKey: ['auth', 'sign-ins'],
        queryFn: listExternalSignIns,
        enabled: !isAuthenticated,
    });

    useEffect(() => {
        if (externalSignIn !== 'complete' || completionStarted.current) {
            return;
        }

        completionStarted.current = true;
        // Replacing a session can remount this page. Consume the callback before the refresh starts.
        void navigate(`/login?${new URLSearchParams({ returnUrl: fromPath })}`, { replace: true });
        void completeExternalSignIn()
            .catch(() => setError(externalSignInError))
            .finally(() => setIsCompleting(false));
    }, [completeExternalSignIn, externalSignIn, fromPath, navigate]);

    const handleSubmit = useCallback(
        async (event: SubmitEvent<HTMLFormElement>) => {
            event.preventDefault();

            if (!username.trim() || !password) {
                setError('Please enter your username and password.');
                return;
            }

            setError(null);
            setIsSubmitting(true);
            try {
                await login(username, password);
                void navigate(fromPath, { replace: true });
            } catch (err) {
                setError(getErrorMessage(err));
                setIsSubmitting(false);
            }
        },
        [fromPath, login, navigate, password, username],
    );

    if (isLoading || isCompleting) {
        return <RouteLoadingState />;
    }

    if (isAuthenticated) {
        return <Navigate to={fromPath} replace />;
    }

    return (
        <div className="login-page" data-page="login">
            <div className="login-page__card">
                <div className="login-page__brand">
                    <Logo size={48} variant="solid" />
                    <h1 className="login-page__title">{instanceName}</h1>
                    <p className="login-page__subtitle">Sign in to continue</p>
                </div>

                <form className="login-page__form" onSubmit={handleSubmit} noValidate>
                    <div className="login-page__field">
                        <Label htmlFor="login-username" required>
                            Username
                        </Label>
                        <Input
                            id="login-username"
                            type="text"
                            value={username}
                            onChange={(event) => setUsername(event.target.value)}
                            autoComplete="username"
                            autoFocus
                            disabled={isSubmitting}
                            required
                            data-field="username"
                            aria-invalid={!!error}
                            aria-describedby={error ? 'login-error' : undefined}
                        />
                    </div>

                    <div className="login-page__field">
                        <Label htmlFor="login-password" required>
                            Password
                        </Label>
                        <Input
                            id="login-password"
                            type="password"
                            value={password}
                            onChange={(event) => setPassword(event.target.value)}
                            autoComplete="current-password"
                            disabled={isSubmitting}
                            required
                            data-field="password"
                            aria-invalid={!!error}
                            aria-describedby={error ? 'login-error' : undefined}
                        />
                    </div>

                    {error && (
                        <p id="login-error" className="login-page__error" role="alert" data-testid="login-error">
                            {error}
                        </p>
                    )}

                    <Button
                        type="submit"
                        variant="primary"
                        size="lg"
                        loading={isSubmitting}
                        className="login-page__submit"
                        data-action="sign-in"
                        aria-label="Sign in"
                    >
                        <SignInIcon weight="bold" aria-hidden="true" />
                        Sign in
                    </Button>
                </form>

                {(signIns.data?.length ?? 0) > 0 && (
                    <div className="login-page__external" data-testid="external-sign-ins">
                        {signIns.data?.map((signIn) => (
                            <Button
                                key={signIn.path}
                                asChild
                                variant="secondary"
                                size="lg"
                                className="login-page__submit"
                                data-action="external-sign-in"
                            >
                                <a href={getExternalSignInUrl(signIn, fromPath)}>{signIn.name}</a>
                            </Button>
                        ))}
                    </div>
                )}
            </div>
        </div>
    );
}

LoginPage.displayName = 'LoginPage';

export default LoginPage;
