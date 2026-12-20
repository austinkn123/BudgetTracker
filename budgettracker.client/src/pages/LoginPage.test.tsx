import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import LoginPage from './LoginPage';

const signIn = vi.fn();
const confirmMfa = vi.fn();
const resendSignUpCode = vi.fn();
vi.mock('../auth/useAuth', () => ({ useAuth: () => ({ signIn, confirmMfa, resendSignUpCode }) }));

const renderLogin = (entry = '/login') =>
  render(
    <MemoryRouter initialEntries={[entry]}>
      <Routes>
        <Route path="/login" element={<LoginPage />} />
        <Route path="/" element={<p>Dashboard</p>} />
        <Route path="/transactions" element={<p>Transactions</p>} />
        <Route path="/signup" element={<p>Enter your code</p>} />
      </Routes>
    </MemoryRouter>,
  );

const submitPassword = async (user: ReturnType<typeof userEvent.setup>) => {
  await user.type(screen.getByLabelText('Email'), 'me@example.com');
  await user.type(screen.getByLabelText('Password'), 'hunter22');
  await user.click(screen.getByRole('button', { name: 'Sign in' }));
};

describe('LoginPage', () => {
  beforeEach(() => vi.resetAllMocks());

  it('goes straight to the dashboard when no code is needed', async () => {
    const user = userEvent.setup();
    signIn.mockResolvedValue({ step: 'done' });
    renderLogin();

    await submitPassword(user);

    expect(await screen.findByText('Dashboard')).toBeInTheDocument();
  });

  it('returns to the page that asked for sign-in', async () => {
    const user = userEvent.setup();
    signIn.mockResolvedValue({ step: 'done' });
    renderLogin('/login?next=%2Ftransactions');

    await submitPassword(user);

    expect(await screen.findByText('Transactions')).toBeInTheDocument();
  });

  it('returns to that page after the authenticator code too', async () => {
    const user = userEvent.setup();
    signIn.mockResolvedValue({ step: 'totp' });
    confirmMfa.mockResolvedValue(undefined);
    renderLogin('/login?next=%2Ftransactions');

    await submitPassword(user);
    await user.type(await screen.findByLabelText('6-digit code'), '123456');
    await user.click(screen.getByRole('button', { name: 'Verify' }));

    expect(await screen.findByText('Transactions')).toBeInTheDocument();
  });

  it('ignores a next that points off the app', async () => {
    const user = userEvent.setup();
    signIn.mockResolvedValue({ step: 'done' });
    renderLogin('/login?next=%2F%2Fevil.example');

    await submitPassword(user);

    expect(await screen.findByText('Dashboard')).toBeInTheDocument();
  });

  it('asks for the authenticator code, then signs in', async () => {
    const user = userEvent.setup();
    signIn.mockResolvedValue({ step: 'totp' });
    confirmMfa.mockResolvedValue(undefined);
    renderLogin();

    await submitPassword(user);
    await user.type(await screen.findByLabelText('6-digit code'), '123456');
    await user.click(screen.getByRole('button', { name: 'Verify' }));

    await waitFor(() => expect(confirmMfa).toHaveBeenCalledWith('123456'));
    expect(await screen.findByText('Dashboard')).toBeInTheDocument();
  });

  it('rejects a code that is not 6 digits without calling Cognito', async () => {
    const user = userEvent.setup();
    signIn.mockResolvedValue({ step: 'totp' });
    renderLogin();

    await submitPassword(user);
    await user.type(await screen.findByLabelText('6-digit code'), '12ab');
    await user.click(screen.getByRole('button', { name: 'Verify' }));

    expect(await screen.findByText('Enter the 6-digit code')).toBeInTheDocument();
    expect(confirmMfa).not.toHaveBeenCalled();
  });

  it('shows the setup key and link the first time', async () => {
    const user = userEvent.setup();
    signIn.mockResolvedValue({
      step: 'totpSetup',
      sharedSecret: 'ABCDEFGH',
      setupUri: 'otpauth://totp/BudgetTracker:me@example.com?secret=ABCDEFGH',
    });
    renderLogin();

    await submitPassword(user);

    expect(await screen.findByText('ABCD EFGH')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Open in authenticator app' })).toHaveAttribute(
      'href',
      'otpauth://totp/BudgetTracker:me@example.com?secret=ABCDEFGH',
    );
  });

  it('shows the error and stays on the code step when the code is wrong', async () => {
    const user = userEvent.setup();
    signIn.mockResolvedValue({ step: 'totp' });
    confirmMfa.mockRejectedValue(new Error('Invalid code received for user'));
    renderLogin();

    await submitPassword(user);
    await user.type(await screen.findByLabelText('6-digit code'), '000000');
    await user.click(screen.getByRole('button', { name: 'Verify' }));

    expect(await screen.findByText('Invalid code received for user')).toBeInTheDocument();
    expect(screen.getByLabelText('6-digit code')).toBeInTheDocument();
  });

  it('goes back to the password step from the code step, clearing the error', async () => {
    // A wrong or expired code would otherwise leave reloading the page as the only way out.
    const user = userEvent.setup();
    signIn.mockResolvedValue({ step: 'totp' });
    confirmMfa.mockRejectedValue(new Error('Invalid code'));
    renderLogin();

    await submitPassword(user);
    await user.type(await screen.findByLabelText('6-digit code'), '123456');
    await user.click(screen.getByRole('button', { name: 'Verify' }));
    expect(await screen.findByText('Invalid code')).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Back to sign in' }));

    expect(screen.getByLabelText('Email')).toBeInTheDocument();
    expect(screen.queryByLabelText('6-digit code')).not.toBeInTheDocument();
    expect(screen.queryByText('Invalid code')).not.toBeInTheDocument();

    expect(screen.getByLabelText('Email')).toHaveValue('me@example.com');
    expect(screen.getByLabelText('Password')).toHaveValue('');

    signIn.mockResolvedValue({ step: 'done' });
    await user.type(screen.getByLabelText('Password'), 'hunter22');
    await user.click(screen.getByRole('button', { name: 'Sign in' }));
    await waitFor(() => expect(signIn).toHaveBeenLastCalledWith('me@example.com', 'hunter22'));
    expect(await screen.findByText('Dashboard')).toBeInTheDocument();
  });

  it('sends an account that was never confirmed to enter a fresh code', async () => {
    const user = userEvent.setup();
    signIn.mockRejectedValue(Object.assign(new Error('User is not confirmed.'), { name: 'UserNotConfirmedException' }));
    resendSignUpCode.mockResolvedValue(undefined);
    renderLogin();

    await submitPassword(user);

    expect(await screen.findByText('Enter your code')).toBeInTheDocument();
    expect(resendSignUpCode).toHaveBeenCalledWith('me@example.com');
  });
});
