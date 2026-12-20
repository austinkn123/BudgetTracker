import { render, screen } from '@testing-library/react';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import ProtectedRoute from './ProtectedRoute';

const auth = vi.hoisted(() => ({ isAuthenticated: false, isLoading: false }));
vi.mock('./useAuth', () => ({ useAuth: () => auth }));

const LoginProbe = () => {
  const { pathname, search } = useLocation();
  return <p>{`at ${pathname}${search}`}</p>;
};

const renderAt = (entry: string) =>
  render(
    <MemoryRouter initialEntries={[entry]}>
      <Routes>
        <Route path="/login" element={<LoginProbe />} />
        <Route element={<ProtectedRoute />}>
          <Route path="/" element={<p>Home</p>} />
          <Route path="/transactions" element={<p>Transactions</p>} />
        </Route>
      </Routes>
    </MemoryRouter>,
  );

describe('ProtectedRoute', () => {
  beforeEach(() => {
    auth.isAuthenticated = false;
    auth.isLoading = false;
  });

  it('sends a signed-out visit to sign in, remembering the page', () => {
    renderAt('/transactions?q=rent');

    expect(screen.getByText('at /login?next=%2Ftransactions%3Fq%3Drent')).toBeInTheDocument();
  });

  it('sends a signed-out visit to Home to plain sign in', () => {
    renderAt('/');

    expect(screen.getByText('at /login')).toBeInTheDocument();
  });

  it('shows the page when signed in', () => {
    auth.isAuthenticated = true;
    renderAt('/transactions');

    expect(screen.getByText('Transactions')).toBeInTheDocument();
  });
});
