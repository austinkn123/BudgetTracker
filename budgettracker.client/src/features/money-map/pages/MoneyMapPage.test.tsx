import { act, render } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { CashFlowQuery } from '../../../shared/types/api';
import MoneyMapPage from './MoneyMapPage';

/** The windows Home asked for, newest last. */
const asked = vi.hoisted(() => ({ analysis: [] as { from: Date; to: Date }[], cashFlow: [] as CashFlowQuery[] }));

const pending = { data: undefined, isPending: true, error: null, refetch: () => undefined, isFetching: false };

vi.mock('../../dashboard/hooks/useBudgetAnalysis', () => ({
  useBudgetAnalysis: (from: Date, to: Date) => {
    asked.analysis.push({ from, to });
    return { data: undefined };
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
vi.mock('../../linked-accounts/hooks/usePlaidConnections', () => ({ usePlaidConnections: () => ({ data: [] }) }));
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
