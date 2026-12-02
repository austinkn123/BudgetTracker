import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { beforeEach, describe, expect, it, vi } from 'vitest';

import type { PlaidConnectionView } from '../../shared/types/api';
import { CHASE } from '../../test/plaidFixtures';
import PlanTab from './PlanTab';

const plans = vi.hoisted(() => ({ isError: false, refetch: vi.fn() }));
const categories = vi.hoisted(() => ({ isError: false, refetch: vi.fn() }));
const plaid = vi.hoisted(() => ({ connections: [] as PlaidConnectionView[], isSuccess: true }));

vi.mock('./hooks/useBudgetPlans', () => ({
  useBudgetPlans: () => ({
    data: plans.isError ? undefined : [],
    isLoading: false,
    isFetching: false,
    isError: plans.isError,
    refetch: plans.refetch,
  }),
}));
vi.mock('../categories/hooks/useCategories', () => ({
  useCategories: () => ({
    data: categories.isError ? undefined : [],
    isLoading: false,
    isFetching: false,
    isError: categories.isError,
    refetch: categories.refetch,
  }),
}));
vi.mock('../linked-accounts/hooks/usePlaidConnections', () => ({
  PLAID_CONNECTIONS_QUERY_KEY: ['plaid', 'connections'],
  usePlaidConnections: () => ({ data: plaid.isSuccess ? plaid.connections : undefined, isSuccess: plaid.isSuccess }),
}));
vi.mock('./BudgetPlansSection', () => ({ default: () => <p>plans section</p> }));
vi.mock('../categories/CategoriesSection', () => ({ default: () => <p>categories section</p> }));

const renderTab = () =>
  render(
    <MemoryRouter>
      <PlanTab />
    </MemoryRouter>,
  );

describe('PlanTab', () => {
  beforeEach(() => {
    plans.isError = false;
    plans.refetch = vi.fn();
    categories.isError = false;
    categories.refetch = vi.fn();
    plaid.connections = [CHASE];
    plaid.isSuccess = true;
  });

  it('shows both sections when the reads succeed', () => {
    renderTab();

    expect(screen.getByText('plans section')).toBeInTheDocument();
    expect(screen.getByText('categories section')).toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
  });

  it.each([
    [
      'plans',
      () => {
        plans.isError = true;
      },
    ],
    [
      'categories',
      () => {
        categories.isError = true;
      },
    ],
  ])('offers Try again instead of "none yet" when the %s read fails', async (_, fail) => {
    fail();
    renderTab();

    expect(screen.getByRole('alert')).toHaveTextContent("Couldn't load your plans and categories");
    expect(screen.queryByText('plans section')).not.toBeInTheDocument();
    expect(screen.queryByText('categories section')).not.toBeInTheDocument();

    await userEvent.click(screen.getByRole('button', { name: 'Try again' }));
    expect(plans.refetch).toHaveBeenCalledOnce();
    expect(categories.refetch).toHaveBeenCalledOnce();
  });

  it('says the amounts come from the bank once one is linked', () => {
    renderTab();

    expect(screen.getByText('Four short questions, with amounts filled in from your bank.')).toBeInTheDocument();
  });

  it('does not promise bank amounts when no bank is linked', () => {
    plaid.connections = [];
    renderTab();

    expect(screen.getByText(/Link a bank and we fill in the amounts/)).toBeInTheDocument();
    expect(screen.queryByText(/filled in from your bank/)).not.toBeInTheDocument();
  });

  it('keeps the usual wording while it is not yet known whether a bank is linked', () => {
    plaid.isSuccess = false;
    renderTab();

    expect(screen.getByText('Four short questions, with amounts filled in from your bank.')).toBeInTheDocument();
  });
});
