import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import SignUpPage from './SignUpPage';

const signUp = vi.fn();
const confirmSignUp = vi.fn();
const resendSignUpCode = vi.fn();
const signIn = vi.fn();
vi.mock('../auth/useAuth', () => ({ useAuth: () => ({ signUp, confirmSignUp, resendSignUpCode, signIn }) }));

const renderSignUp = (state?: { email: string }) =>
  render(
    <MemoryRouter initialEntries={[{ pathname: '/signup', state }]}>
      <Routes>
        <Route path="/signup" element={<SignUpPage />} />
        <Route path="/" element={<p>Home</p>} />
        <Route path="/login" element={<p>Login</p>} />
      </Routes>
    </MemoryRouter>,
  );

const fillDetails = async (user: ReturnType<typeof userEvent.setup>, password = 'Hunter22!') => {
  await user.type(screen.getByLabelText('Email'), 'new@example.com');
  await user.type(screen.getByLabelText('Password'), password);
  await user.type(screen.getByLabelText('Confirm password'), password);
  await user.click(screen.getByRole('button', { name: 'Create account' }));
};

describe('SignUpPage', () => {
  beforeEach(() => vi.resetAllMocks());

  it('creates the account, confirms the emailed code and signs straight in', async () => {
    const user = userEvent.setup();
    signUp.mockResolvedValue(undefined);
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
});
