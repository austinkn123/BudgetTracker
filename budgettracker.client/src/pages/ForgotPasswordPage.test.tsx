import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import ForgotPasswordPage from './ForgotPasswordPage';

const forgotPassword = vi.fn();
const confirmForgotPassword = vi.fn();
const signInEndingOtherSessions = vi.fn();
const confirmMfa = vi.fn();
const signOutEverywhere = vi.fn();
vi.mock('../auth/useAuth', () => ({
  useAuth: () => ({ forgotPassword, confirmForgotPassword, signInEndingOtherSessions, confirmMfa, signOutEverywhere }),
}));

const renderForgot = (state?: { email: string }) =>
  render(
    <MemoryRouter initialEntries={[{ pathname: '/forgot', state }]}>
      <Routes>
        <Route path="/forgot" element={<ForgotPasswordPage />} />
        <Route path="/" element={<p>Home</p>} />
        <Route path="/login" element={<p>Login</p>} />
      </Routes>
    </MemoryRouter>,
  );

const requestCode = async (user: ReturnType<typeof userEvent.setup>) => {
  await user.type(screen.getByLabelText('Email'), 'me@example.com');
  await user.click(screen.getByRole('button', { name: 'Send reset code' }));
};

const resetPassword = async (user: ReturnType<typeof userEvent.setup>, code = '123456') => {
  await user.type(await screen.findByLabelText('Confirmation code'), code);
  await user.type(screen.getByLabelText('New password'), 'NewPass1!');
  await user.type(screen.getByLabelText('Confirm password'), 'NewPass1!');
  await user.click(screen.getByRole('button', { name: 'Reset password' }));
};

describe('ForgotPasswordPage', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    forgotPassword.mockResolvedValue({ deliveryMedium: 'EMAIL' });
    confirmForgotPassword.mockResolvedValue(undefined);
  });

  it('resets the password, then signs in with every other device signed out', async () => {
    const user = userEvent.setup();
    signInEndingOtherSessions.mockResolvedValue({ step: 'done' });
    renderForgot();

    await requestCode(user);
    await resetPassword(user);

    expect(await screen.findByText('Home')).toBeInTheDocument();
    expect(forgotPassword).toHaveBeenCalledWith('me@example.com');
    expect(confirmForgotPassword).toHaveBeenCalledWith('me@example.com', '123456', 'NewPass1!');
    expect(signInEndingOtherSessions).toHaveBeenCalledWith('me@example.com', 'NewPass1!');
  });

  it('asks an authenticator account for its code, then signs out everywhere', async () => {
    const user = userEvent.setup();
    signInEndingOtherSessions.mockResolvedValue({ step: 'totp' });
    confirmMfa.mockResolvedValue(undefined);
    signOutEverywhere.mockResolvedValue(undefined);
    renderForgot();

    await requestCode(user);
    await resetPassword(user);
    await user.type(await screen.findByLabelText('6-digit code'), '654321');
    await user.click(screen.getByRole('button', { name: 'Verify' }));

    expect(await screen.findByText(/every device signed out/)).toBeInTheDocument();
    expect(confirmMfa).toHaveBeenCalledWith('654321');
    expect(signOutEverywhere).toHaveBeenCalledTimes(1);
    expect(await screen.findByText('Login', {}, { timeout: 3000 })).toBeInTheDocument();
  });

  it('shows why a reset failed and does not sign in', async () => {
    const user = userEvent.setup();
    confirmForgotPassword.mockRejectedValue(new Error('Invalid confirmation code. Please try again.'));
    renderForgot();

    await requestCode(user);
    await resetPassword(user);

    expect(await screen.findByText('Invalid confirmation code. Please try again.')).toBeInTheDocument();
    expect(signInEndingOtherSessions).not.toHaveBeenCalled();
  });

  it('still sends them to sign in when signing in after the reset fails', async () => {
    const user = userEvent.setup();
    signInEndingOtherSessions.mockRejectedValue(new Error('Network error'));
    renderForgot();

    await requestCode(user);
    await resetPassword(user);

    expect(await screen.findByText('Password updated. Taking you to sign in…')).toBeInTheDocument();
    expect(screen.queryByText('Network error')).not.toBeInTheDocument();
    expect(await screen.findByText('Login', {}, { timeout: 3000 })).toBeInTheDocument();
  });

  it('sends a new code on request', async () => {
    const user = userEvent.setup();
    renderForgot();

    await requestCode(user);
    await user.click(await screen.findByRole('button', { name: 'Send a new code' }));

    expect(await screen.findByText('New code sent to me@example.com')).toBeInTheDocument();
    expect(forgotPassword).toHaveBeenCalledTimes(2);
  });

  it('starts with the email sign-up sent it', async () => {
    renderForgot({ email: 'pending@example.com' });

    expect(screen.getByLabelText('Email')).toHaveValue('pending@example.com');
  });
});
