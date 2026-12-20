import { act, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { CashFlowQuery, PlaidConnectionView, PlanPerformance } from '../../../shared/types/api';
import { CHASE } from '../../../test/plaidFixtures';
import MoneyMapPage from './MoneyMapPage';

/** The windows Home asked for, newest last. */
const asked = vi.hoisted(() => ({ analysis: [] as { from: Date; to: Date }[], cashFlow: [] as CashFlowQuery[] }));
const state = vi.hoisted(() => ({
  planMonth: undefined as PlanPerformance | undefined,
  connections: { data: [] as PlaidConnectionView[], isSuccess: false },
}));

const pending = { data: undefined, isPending: true, error: null, refetch: () => undefined, isFetching: false };

vi.mock('../../dashboard/hooks/useBudgetAnalysis', () => ({
  useBudgetAnalysis: (from: Date, to: Date) => {
    asked.analysis.push({ from, to });
    return { data: state.planMonth ? { planMonth: state.planMonth } : undefined };
  },
}));
vi.mock('../../cash-flow/hooks/useCashFlow', () => ({
  useCashFlow: (query: CashFlowQuery) => {
    asked.cashFlow.push(query);
    return pending;
  },
}));
vi.mock('../hooks/useMoneyMap', () => ({ useMoneyMap: () => pending }));
vi.mock('../../linked-accounts/hooks/useSyncOnOpen', () => ({ useSyncOnOpen: () => undefined }));
vi.mock('../../linked-accounts/hooks/usePlaidConnections', () => ({ usePlaidConnections: () => state.connections }));
vi.mock('../../linked-accounts/components/ReconnectAlert', () => ({ default: () => null }));
vi.mock('../../linked-accounts/components/ConnectBankPrompt', () => ({ default: () => null }));
vi.mock('../../webull/hooks/useWebull', () => ({ useWebull: () => ({ data: undefined }), useWebullRefreshOnOpen: () => undefined }));
vi.mock('../../categories/hooks/useCategories', () => ({ useCategories: () => ({ data: [] }) }));
vi.mock('../../transactions/hooks/useTransactionSummary', () => ({ useTransactionSummary: () => ({ data: undefined }) }));
vi.mock('../../dashboard/components/NetWorthCard', () => ({ default: () => null }));

const renderHome = () =>
  render(
    <MemoryRouter>
      <MoneyMapPage />
    </MemoryRouter>,
  );

const lastAnalysis = () => asked.analysis[asked.analysis.length - 1];
const lastCashFlow = () => asked.cashFlow[asked.cashFlow.length - 1];

// Home left open (a pinned tab, or a phone app in the background) must move on with the calendar, not keep the
// month it was opened in.
describe('Home across a month change', () => {
  beforeEach(() => {
    asked.analysis.length = 0;
    asked.cashFlow.length = 0;
  });
  afterEach(() => vi.useRealTimers());

  it('moves to the new month at midnight while it stays open', () => {
    vi.useFakeTimers({ now: new Date(2026, 10, 30, 23, 59) });
    renderHome();
    expect(lastAnalysis()).toEqual({ from: new Date(2026, 10, 1), to: new Date(2026, 10, 30, 23, 59, 59, 999) });
    expect(lastCashFlow()).toMatchObject({ from: '2025-12-01', to: '2026-11-30' });

    act(() => vi.advanceTimersByTime(2 * 60_000));

    expect(lastAnalysis()).toEqual({ from: new Date(2026, 11, 1), to: new Date(2026, 11, 31, 23, 59, 59, 999) });
    expect(lastCashFlow()).toMatchObject({ from: '2026-01-01', to: '2026-12-01' });
  });

  it('catches up when it is shown again after sleeping through the change', () => {
    vi.useFakeTimers({ now: new Date(2026, 10, 30, 21, 0) });
    renderHome();

    // A sleeping phone runs no timers, so the midnight one never fired.
    vi.setSystemTime(new Date(2026, 11, 2, 18, 0));
    act(() => {
      document.dispatchEvent(new Event('visibilitychange'));
    });

    expect(lastAnalysis()).toEqual({ from: new Date(2026, 11, 1), to: new Date(2026, 11, 31, 23, 59, 59, 999) });
    expect(lastCashFlow()).toMatchObject({ from: '2026-01-01', to: '2026-12-02' });
  });
});

// QA L3: with a plan but no bank, spending reads $0, which called the month "cruising".
describe('Home this month', () => {
  const december: PlanPerformance = {
    plan: { id: 1, name: 'My budget', planMonth: '2026-12-01' },
    analyzedMonth: '2026-12-01',
    pacing: {
      daysElapsed: 10, daysInMonth: 31, daysPct: 0.32, spentPct: 0, expectedPct: 0.3, projectedEnd: 0,
      pacingDelta: -0.3, status: 'Ahead', plannedExpenses: 3880, actualExpenses: 0,
      remaining: 3880, perDiemToStay: 0,
    },
    byCategory: [],
    byBucket: [],
    income: 0,
    expenses: 0,
  };

  beforeEach(() => {
    state.planMonth = december;
  });
  afterEach(() => {
    state.planMonth = undefined;
    state.connections = { data: [], isSuccess: false };
  });

  it('names the month instead of judging the pace when no bank is linked', () => {
    state.connections = { data: [], isSuccess: true };
    renderHome();

    expect(screen.getByRole('heading', { name: 'Your plan for December' })).toBeInTheDocument();
    expect(screen.getByText(/Link a bank to see this month's spending/)).toBeInTheDocument();
    expect(screen.queryByText(/cruising/)).not.toBeInTheDocument();
  });

  it('judges the pace once a bank is linked', () => {
    state.connections = { data: [CHASE], isSuccess: true };
    renderHome();

    expect(screen.getByRole('heading', { name: "You're cruising in December" })).toBeInTheDocument();
  });
});
