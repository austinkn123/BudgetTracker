import { createContext } from 'react';

// Lives apart from AuthProvider so AuthContext.tsx exports only components (react-refresh).
export type AuthUser = {
  username: string;
  email: string;
};

/** Where sign-in stands after the password: finished, or waiting on an authenticator code. */
export type SignInResult =
  | { step: 'done' }
  | { step: 'totp' }
  | { step: 'totpSetup'; sharedSecret: string; setupUri: string };

export type AuthContextType = {
  user: AuthUser | null;
  idToken: string | null;
  isAuthenticated: boolean;
  isLoading: boolean;
  signIn: (email: string, password: string) => Promise<SignInResult>;
  /** Submit the 6-digit authenticator code for the sign-in that signIn started. */
  confirmMfa: (code: string) => Promise<void>;
  /**
   * Create the account; Cognito emails a 6-digit code to confirm it. 'unconfirmed' means the email already had an
   * account that was never confirmed: a new code went to it, and its password must be reset once it is confirmed.
   */
  signUp: (email: string, password: string) => Promise<'created' | 'unconfirmed'>;
  confirmSignUp: (email: string, code: string) => Promise<void>;
  resendSignUpCode: (email: string) => Promise<void>;
  forgotPassword: (email: string) => Promise<{ deliveryMedium: string }>;
  confirmForgotPassword: (email: string, code: string, newPassword: string) => Promise<void>;
  /** Sign in after a reset and end every other session; an authenticator account stops at its code step. */
  signInEndingOtherSessions: (email: string, password: string) => Promise<SignInResult>;
  /** Sign out here and end every session the account has elsewhere. */
  signOutEverywhere: () => Promise<void>;
  signOut: () => Promise<void>;
};

export const AuthContext = createContext<AuthContextType | undefined>(undefined);
