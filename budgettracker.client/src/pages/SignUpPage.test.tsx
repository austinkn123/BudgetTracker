import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import SignUpPage from './SignUpPage';

const signUp = vi.fn();
const confirmSignUp = vi.fn();
const resendSignUpCode = vi.fn();
const signIn = vi.fn();
vi.mock('../auth/useAuth', () => ({ useAuth: () => ({ signUp, confirmSignUp, resendSignUpCode, signIn }) }));
const isSignUpOpen = vi.fn();
vi.mock('../shared/services/user.service', () => ({ userService: { isSignUpOpen: () => isSignUpOpen() } }));

const ForgotProbe = () => <p>Reset for {(useLocation().state as { email: string }).email}</p>;

const renderSignUp = (state?: { email: string }) =>
  render(
    <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={[{ pathname: '/signup', state }]}>
        <Routes>
          <Route path="/signup" element={<SignUpPage />} />
          <Route path="/" element={<p>Home</p>} />
          <Route path="/login" element={<p>Login</p>} />
          <Route path="/forgot" element={<ForgotProbe />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );

const fillDetails = async (user: ReturnType<typeof userEvent.setup>, password = 'Hunter22!') => {
  await user.type(screen.getByLabelText('Email'), 'new@example.com');
  await user.type(screen.getByLabelText('Password'), password);
  await user.type(screen.getByLabelText('Confirm password'), password);
  await user.click(screen.getByRole('button', { name: 'Create account' }));
};

describe('SignUpPage', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    isSignUpOpen.mockResolvedValue(true);
  });

  it('shows sign-ups are closed, with no form, once the user cap is reached', async () => {
    isSignUpOpen.mockResolvedValue(false);
    renderSignUp();

    expect(await screen.findByText('Sign-ups are closed')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Create account' })).not.toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Sign in' })).toBeInTheDocument();
  });

  it('creates the account, confirms the emailed code and signs straight in', async () => {
    const user = userEvent.setup();
    signUp.mockResolvedValue('created');
    confirmSignUp.mockResolvedValue(undefined);
    signIn.mockResolvedValue({ step: 'done' });
    renderSignUp();

    await fillDetails(user);
    await user.type(await screen.findByLabelText('6-digit code'), '123456');
    await user.click(screen.getByRole('button', { name: 'Confirm account' }));

    expect(await screen.findByText('Home')).toBeInTheDocument();
    expect(signUp).toHaveBeenCalledWith('new@example.com', 'Hunter22!');
    expect(confirmSignUp).toHaveBeenCalledWith('new@example.com', '123456');
    expect(signIn).toHaveBeenCalledWith('new@example.com', 'Hunter22!');
  });

  it('asks for a symbol before calling Cognito, matching the pool policy', async () => {
    const user = userEvent.setup();
    renderSignUp();

    await fillDetails(user, 'Hunter222');

    expect(await screen.findByText('Password must contain at least one symbol')).toBeInTheDocument();
    expect(signUp).not.toHaveBeenCalled();
  });

  it('shows why Cognito refused the account', async () => {
    const user = userEvent.setup();
    signUp.mockRejectedValue(new Error('An account with this email already exists. Sign in instead.'));
    renderSignUp();

    await fillDetails(user);

    expect(await screen.findByText('An account with this email already exists. Sign in instead.')).toBeInTheDocument();
  });

  it('confirms an account sent from sign-in, resends the code, then goes to sign in', async () => {
    const user = userEvent.setup();
    resendSignUpCode.mockResolvedValue(undefined);
    confirmSignUp.mockResolvedValue(undefined);
    renderSignUp({ email: 'pending@example.com' });

    await user.click(screen.getByRole('button', { name: 'Send a new code' }));
    expect(await screen.findByText('New code sent to pending@example.com.')).toBeInTheDocument();

    await user.type(screen.getByLabelText('6-digit code'), '654321');
    await user.click(screen.getByRole('button', { name: 'Confirm account' }));

    expect(await screen.findByText('Login')).toBeInTheDocument();
    await waitFor(() => expect(confirmSignUp).toHaveBeenCalledWith('pending@example.com', '654321'));
    expect(signIn).not.toHaveBeenCalled();
  });

  it('confirms an email that was never confirmed, then sends it to choose a new password', async () => {
    const user = userEvent.setup();
    signUp.mockResolvedValue('unconfirmed');
    confirmSignUp.mockResolvedValue(undefined);
    renderSignUp();

    await fillDetails(user);
    expect(await screen.findByText(/never confirmed, so we sent it a new code/)).toBeInTheDocument();
    await user.type(screen.getByLabelText('6-digit code'), '123456');
    await user.click(screen.getByRole('button', { name: 'Confirm account' }));

    expect(await screen.findByText('Reset for new@example.com')).toBeInTheDocument();
    expect(confirmSignUp).toHaveBeenCalledWith('new@example.com', '123456');
    // Someone else may have set that password, so it is never used to sign in.
    expect(signIn).not.toHaveBeenCalled();
  });
});
