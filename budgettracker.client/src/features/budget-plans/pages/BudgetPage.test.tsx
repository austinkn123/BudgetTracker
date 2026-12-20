import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { beforeEach, describe, expect, it, vi } from 'vitest';

import type { MoneyMap, MoneyMapLine, PlaidConnectionView } from '../../../shared/types/api';
import { CHASE } from '../../../test/plaidFixtures';
import { createQueryWrapper, createTestQueryClient } from '../../../test/renderWithQueryClient';
import BudgetPage from './BudgetPage';

const map = vi.hoisted(() => ({ refetch: vi.fn(), isError: true, data: undefined as MoneyMap | undefined }));
const plaid = vi.hoisted(() => ({ connections: [] as PlaidConnectionView[] }));

vi.mock('../../money-map/hooks/useMoneyMap', () => ({
  useMoneyMap: () => ({
    data: map.data,
    isPending: false,
    isFetching: false,
    error: map.isError ? new Error('500') : null,
    refetch: map.refetch,
  }),
}));
vi.mock('../../linked-accounts/hooks/usePlaidConnections', () => ({
  PLAID_CONNECTIONS_QUERY_KEY: ['plaid', 'connections'],
  usePlaidConnections: () => ({ data: plaid.connections, isSuccess: true }),
}));
vi.mock('../PlanTab', () => ({ default: () => <p>plan tab</p> }));

const renderPage = () => {
  const Wrapper = createQueryWrapper(createTestQueryClient());
  render(
    <Wrapper>
      <MemoryRouter>
        <BudgetPage />
      </MemoryRouter>
    </Wrapper>,
  );
};

describe('BudgetPage', () => {
  beforeEach(() => {
    map.refetch = vi.fn();
    map.isError = true;
    map.data = undefined;
    plaid.connections = [CHASE];
  });

  it('offers Try again when the budget fails to load', async () => {
    renderPage();

    expect(screen.getByRole('alert')).toHaveTextContent("Couldn't load your budget");
    expect(screen.queryByText(/server and database/)).not.toBeInTheDocument();

    await userEvent.click(screen.getByRole('button', { name: 'Try again' }));
    expect(map.refetch).toHaveBeenCalledOnce();
  });

  it('asks someone with no bank linked to connect one', () => {
    plaid.connections = [];
    renderPage();

    expect(screen.getByText('No bank linked yet')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Connect a bank' })).toBeInTheDocument();
  });

  it('does not ask once a bank is linked', () => {
    renderPage();

    expect(screen.queryByText('No bank linked yet')).not.toBeInTheDocument();
  });

  const line = (name: string, planMonthly: number, actualMonthly: number): MoneyMapLine =>
    ({ categoryId: null, name, bucket: planMonthly > 0 ? 'Buffer' : null, cadence: planMonthly > 0 ? 'Monthly' : null,
       planMonthly, actualMonthly, topPayees: [] }) as unknown as MoneyMapLine;
  const moneyMap = (planName: string | null, lines: MoneyMapLine[]): MoneyMap => ({
    planName,
    from: '2026-01-01',
    to: '2026-12-10',
    months: 12,
    monthsAveraged: 12,
    plannedIncomeMonthly: 0,
    actualIncomeMonthly: 6540,
    lines,
    upcoming: [],
  });

  it('shows no plan-vs-actual table, and no "$0 planned" sentence, before there is a plan (QA L3)', () => {
    map.isError = false;
    map.data = moneyMap(null, [line('Groceries', 0, 400)]);
    renderPage();

    expect(screen.queryByText(/The plan spends/)).not.toBeInTheDocument();
    expect(screen.queryByRole('table')).not.toBeInTheDocument();
    expect(screen.getByText('plan tab')).toBeInTheDocument();
  });

  it('shows the plan against the bank once there is a plan', () => {
    map.isError = false;
    map.data = moneyMap('My budget', [line('Groceries', 500, 400)]);
    renderPage();

    expect(screen.getByRole('table')).toBeInTheDocument();
    expect(screen.getByText(/The plan spends \$500/)).toBeInTheDocument();
  });
});
