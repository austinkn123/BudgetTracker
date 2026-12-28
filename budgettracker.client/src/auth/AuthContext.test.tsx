import type { ReactNode } from 'react';
import { QueryClientProvider, type QueryClient } from '@tanstack/react-query';
import { act, renderHook, waitFor } from '@testing-library/react';
import { confirmSignIn, fetchAuthSession, getCurrentUser, resendSignUpCode, signIn, signOut, signUp } from 'aws-amplify/auth';
import { beforeEach, describe, expect, it, vi } from 'vitest';

import { clearUserStorage, USER_STORAGE_KEYS } from '../shared/utils/userStorage';
import { createTestQueryClient } from '../test/renderWithQueryClient';
import { AuthProvider } from './AuthContext';
import { useAuth } from './useAuth';

vi.mock('aws-amplify/auth', () => ({
  getCurrentUser: vi.fn(),
  fetchAuthSession: vi.fn(),
  signIn: vi.fn(),
  confirmSignIn: vi.fn(),
  signOut: vi.fn(),
  resetPassword: vi.fn(),
  confirmResetPassword: vi.fn(),
  signUp: vi.fn(),
  resendSignUpCode: vi.fn(),
}));

const hub = vi.hoisted(() => ({ emit: (() => {}) as (event: string) => void }));

vi.mock('aws-amplify/utils', () => ({
  Hub: {
    listen: (_channel: string, listener: (message: { payload: { event: string } }) => void) => {
      hub.emit = (event) => listener({ payload: { event } });
      return () => {};
    },
  },
}));

const amplifyError = (name: string, message: string) =>
  Object.assign(new Error(message), { name });

const renderAuth = async (queryClient: QueryClient = createTestQueryClient()) => {
  const hook = renderHook(() => useAuth(), {
    wrapper: ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={queryClient}>
        <AuthProvider>{children}</AuthProvider>
      </QueryClientProvider>
    ),
  });
  await waitFor(() => expect(hook.result.current.isLoading).toBe(false));
  return hook;
};

describe('AuthProvider signIn', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    // Boots signed out: Amplify has no current user to restore.
    vi.mocked(getCurrentUser).mockRejectedValueOnce(new Error('No current user'));
  });

  it('clears a stale Amplify session and retries when a user is already signed in', async () => {
    vi.mocked(signIn)
      .mockRejectedValueOnce(
        amplifyError('UserAlreadyAuthenticatedException', 'There is already a signed in user.'),
      )
      .mockResolvedValueOnce({ isSignedIn: true, nextStep: { signInStep: 'DONE' } });
    vi.mocked(signOut).mockResolvedValue();
    vi.mocked(fetchAuthSession).mockResolvedValue({
      tokens: { idToken: { toString: () => 'id-token' } },
    } as never);
    vi.mocked(getCurrentUser).mockResolvedValue({
      username: 'user-1',
      userId: 'user-1',
      signInDetails: { loginId: 'me@example.com' },
    });

    const { result } = await renderAuth();

    await act(() => result.current.signIn('me@example.com', 'hunter22'));

    expect(signOut).toHaveBeenCalledTimes(1);
    expect(signIn).toHaveBeenCalledTimes(2);
    expect(signIn).toHaveBeenLastCalledWith({ username: 'me@example.com', password: 'hunter22' });
    expect(result.current.user).toEqual({ username: 'user-1', email: 'me@example.com' });
    expect(result.current.isAuthenticated).toBe(true);
  });

  it('rethrows other sign-in errors without signing out', async () => {
    vi.mocked(signIn).mockRejectedValue(
      amplifyError('NotAuthorizedException', 'Incorrect username or password.'),
    );

    const { result } = await renderAuth();

    await expect(result.current.signIn('me@example.com', 'wrong')).rejects.toThrow(
      'Incorrect username or password.',
    );
    expect(signOut).not.toHaveBeenCalled();
    expect(signIn).toHaveBeenCalledTimes(1);
    expect(result.current.user).toBeNull();
  });
});

describe('AuthProvider TOTP MFA', () => {
  const signedInSession = () => {
    vi.mocked(fetchAuthSession).mockResolvedValue({
      tokens: { idToken: { toString: () => 'id-token' } },
    } as never);
    vi.mocked(getCurrentUser).mockResolvedValue({
      username: 'user-1',
      userId: 'user-1',
      signInDetails: { loginId: 'me@example.com' },
    });
  };

  beforeEach(() => {
    vi.resetAllMocks();
    vi.mocked(getCurrentUser).mockRejectedValueOnce(new Error('No current user'));
  });

  it('asks for a code, then signs in once the code is confirmed', async () => {
    vi.mocked(signIn).mockResolvedValue({
      isSignedIn: false,
      nextStep: { signInStep: 'CONFIRM_SIGN_IN_WITH_TOTP_CODE' },
    } as never);
    vi.mocked(confirmSignIn).mockResolvedValue({ isSignedIn: true, nextStep: { signInStep: 'DONE' } });
    const { result } = await renderAuth();

    let step: unknown;
    await act(async () => {
      step = await result.current.signIn('me@example.com', 'hunter22');
    });
    expect(step).toEqual({ step: 'totp' });
    expect(result.current.isAuthenticated).toBe(false);

    signedInSession();
    await act(() => result.current.confirmMfa('123456'));

    expect(confirmSignIn).toHaveBeenCalledWith({ challengeResponse: '123456' });
    expect(result.current.isAuthenticated).toBe(true);
  });

  it('hands back the secret and setup link when an authenticator must be set up', async () => {
    vi.mocked(signIn).mockResolvedValue({
      isSignedIn: false,
      nextStep: {
        signInStep: 'CONTINUE_SIGN_IN_WITH_TOTP_SETUP',
        totpSetupDetails: {
          sharedSecret: 'SECRET123',
          getSetupUri: (app: string, account?: string) =>
            new URL(`otpauth://totp/${app}:${account}?secret=SECRET123`),
        },
      },
    } as never);
    const { result } = await renderAuth();

    let step: unknown;
    await act(async () => {
      step = await result.current.signIn('me@example.com', 'hunter22');
    });

    expect(step).toEqual({
      step: 'totpSetup',
      sharedSecret: 'SECRET123',
      setupUri: 'otpauth://totp/BudgetTracker:me@example.com?secret=SECRET123',
    });
  });

  it('picks TOTP when Cognito asks which MFA to set up', async () => {
    vi.mocked(signIn).mockResolvedValue({
      isSignedIn: false,
      nextStep: { signInStep: 'CONTINUE_SIGN_IN_WITH_MFA_SETUP_SELECTION', allowedMFATypes: ['EMAIL', 'TOTP'] },
    } as never);
    vi.mocked(confirmSignIn).mockResolvedValue({
      isSignedIn: false,
      nextStep: { signInStep: 'CONFIRM_SIGN_IN_WITH_TOTP_CODE' },
    } as never);
    const { result } = await renderAuth();

    let step: unknown;
    await act(async () => {
      step = await result.current.signIn('me@example.com', 'hunter22');
    });

    expect(confirmSignIn).toHaveBeenCalledWith({ challengeResponse: 'TOTP' });
    expect(step).toEqual({ step: 'totp' });
  });

  it('stays signed out when the code is wrong', async () => {
    vi.mocked(signIn).mockResolvedValue({
      isSignedIn: false,
      nextStep: { signInStep: 'CONFIRM_SIGN_IN_WITH_TOTP_CODE' },
    } as never);
    vi.mocked(confirmSignIn).mockRejectedValue(amplifyError('CodeMismatchException', 'Invalid code received for user'));
    const { result } = await renderAuth();
    await act(() => result.current.signIn('me@example.com', 'hunter22'));

    await expect(result.current.confirmMfa('000000')).rejects.toThrow('Invalid code received for user');
    expect(result.current.isAuthenticated).toBe(false);
  });
});

describe('AuthProvider after a password reset', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    vi.mocked(getCurrentUser).mockRejectedValueOnce(new Error('No current user'));
    vi.mocked(fetchAuthSession).mockResolvedValue({
      tokens: { idToken: { toString: () => 'id-token' } },
    } as never);
    vi.mocked(getCurrentUser).mockResolvedValue({
      username: 'user-1',
      userId: 'user-1',
      signInDetails: { loginId: 'me@example.com' },
    });
    vi.mocked(signOut).mockResolvedValue();
  });

  it('signs in, signs out everywhere, then signs back in', async () => {
    vi.mocked(signIn).mockResolvedValue({ isSignedIn: true, nextStep: { signInStep: 'DONE' } });
    const { result } = await renderAuth();

    let step: unknown;
    await act(async () => {
      step = await result.current.signInEndingOtherSessions('me@example.com', 'NewPass1!');
    });

    expect(step).toEqual({ step: 'done' });
    expect(signOut).toHaveBeenCalledWith({ global: true });
    expect(signIn).toHaveBeenCalledTimes(2);
    const [first, second] = vi.mocked(signIn).mock.invocationCallOrder;
    const [signOutAt] = vi.mocked(signOut).mock.invocationCallOrder;
    expect(first).toBeLessThan(signOutAt);
    expect(signOutAt).toBeLessThan(second);
    expect(result.current.isAuthenticated).toBe(true);
  });

  it('stops at the authenticator code without signing out', async () => {
    vi.mocked(signIn).mockResolvedValue({
      isSignedIn: false,
      nextStep: { signInStep: 'CONFIRM_SIGN_IN_WITH_TOTP_CODE' },
    } as never);
    const { result } = await renderAuth();

    let step: unknown;
    await act(async () => {
      step = await result.current.signInEndingOtherSessions('me@example.com', 'NewPass1!');
    });

    expect(step).toEqual({ step: 'totp' });
    expect(signOut).not.toHaveBeenCalled();
    expect(signIn).toHaveBeenCalledTimes(1);
  });

  it('signs out every session on request', async () => {
    const { result } = await renderAuth();

    await act(() => result.current.signOutEverywhere());

    expect(signOut).toHaveBeenCalledWith({ global: true });
  });
});

describe('AuthProvider signUp with an email that already has an account', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    vi.mocked(getCurrentUser).mockRejectedValueOnce(new Error('No current user'));
    vi.mocked(signUp).mockRejectedValue(amplifyError('UsernameExistsException', 'User already exists'));
  });

  it('sends a never-confirmed account a new code', async () => {
    vi.mocked(resendSignUpCode).mockResolvedValue({} as never);
    const { result } = await renderAuth();

    await expect(result.current.signUp('me@example.com', 'Hunter22!')).resolves.toBe('unconfirmed');
    expect(resendSignUpCode).toHaveBeenCalledWith({ username: 'me@example.com' });
  });

  it('says to sign in when the account is already confirmed', async () => {
    vi.mocked(resendSignUpCode).mockRejectedValue(
      amplifyError('InvalidParameterException', 'User is already confirmed.'),
    );
    const { result } = await renderAuth();

    await expect(result.current.signUp('me@example.com', 'Hunter22!')).rejects.toThrow(
      'An account with this email already exists. Sign in instead.',
    );
  });
});

describe('AuthProvider clearing the last person\'s data', () => {
  const STORED = Object.values(USER_STORAGE_KEYS);

  const signedInWithData = () => {
    vi.mocked(getCurrentUser).mockResolvedValue({ username: 'user-1', userId: 'user-1' });
    vi.mocked(fetchAuthSession).mockResolvedValue({
      tokens: { idToken: { toString: () => 'id-token' } },
    } as never);
    const queryClient = createTestQueryClient();
    queryClient.setQueryData(['transactions'], [{ payee: 'Rent' }]);
    STORED.forEach((key) => window.localStorage.setItem(key, '{}'));
    window.localStorage.setItem('theme', 'dark');
    return queryClient;
  };

  beforeEach(() => {
    vi.resetAllMocks();
    window.localStorage.clear();
  });

  // Amplify emits signedOut for every way out: the button, a 401, and sign-ups being closed.
  it('drops cached queries and saved answers on sign-out, and keeps device settings', async () => {
    const queryClient = signedInWithData();
    const { result } = await renderAuth(queryClient);
    expect(result.current.isAuthenticated).toBe(true);

    act(() => hub.emit('signedOut'));

    expect(queryClient.getQueryCache().getAll()).toEqual([]);
    expect(STORED.map((key) => window.localStorage.getItem(key))).toEqual(STORED.map(() => null));
    expect(window.localStorage.getItem('theme')).toBe('dark');
    expect(result.current.isAuthenticated).toBe(false);
  });

  it('drops saved answers when the session ended while the app was closed', async () => {
    const queryClient = signedInWithData();
    vi.mocked(getCurrentUser).mockRejectedValue(
      amplifyError('UserUnAuthenticatedException', 'User needs to be authenticated to call this API.'),
    );

    await renderAuth(queryClient);

    expect(STORED.map((key) => window.localStorage.getItem(key))).toEqual(STORED.map(() => null));
  });

  it('keeps saved answers when the session only could not be checked', async () => {
    const queryClient = signedInWithData();
    vi.mocked(getCurrentUser).mockRejectedValue(amplifyError('NetworkError', 'A network error has occurred.'));

    await renderAuth(queryClient);

    expect(STORED.map((key) => window.localStorage.getItem(key))).toEqual(STORED.map(() => '{}'));
  });

  it('still signs out when storage is blocked', () => {
    const removeItem = vi.spyOn(Storage.prototype, 'removeItem').mockImplementation(() => {
      throw new Error('blocked');
    });

    expect(clearUserStorage).not.toThrow();
    removeItem.mockRestore();
  });
});
