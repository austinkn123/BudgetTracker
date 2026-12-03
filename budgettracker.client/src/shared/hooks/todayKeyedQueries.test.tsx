import { renderHook, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { createQueryWrapper, createTestQueryClient } from '../../test/renderWithQueryClient';
import { useBudgetAnalysis } from '../../features/dashboard/hooks/useBudgetAnalysis';
import { useMoneyMap } from '../../features/money-map/hooks/useMoneyMap';

const requested = vi.hoisted(() => ({ urls: [] as string[] }));

vi.mock('../api', () => ({
  default: {
    get: vi.fn(async (url: string, config?: { params?: Record<string, unknown> }) => {
      requested.urls.push(`${url}?today=${String(config?.params?.today)}`);
      return { data: {} };
    }),
  },
}));

/*
 * These answers depend on the browser's date (pacing, the averaging window, bills ahead), so a cached answer from
 * yesterday must not be served today: the first render on a new day reads again, with the new date.
 */
describe.each<[string, string, () => unknown]>([
  ['useMoneyMap', '/money-map', () => useMoneyMap(12)],
  ['useBudgetAnalysis', '/budget-analysis', () => useBudgetAnalysis(new Date(2026, 11, 1), new Date(2026, 11, 31), 3)],
])('%s', (_name, path, useHook) => {
  afterEach(() => {
    requested.urls.length = 0;
    vi.useRealTimers();
  });

  it('reads again with the new date once the day changes', async () => {
    // Only Date is faked: TanStack Query needs real timers to deliver results.
    vi.useFakeTimers({ now: new Date(2026, 11, 1, 23, 59), toFake: ['Date'] });
    const { rerender } = renderHook(useHook, { wrapper: createQueryWrapper(createTestQueryClient()) });
    await waitFor(() => expect(requested.urls).toEqual([`${path}?today=2026-12-01`]));

    vi.setSystemTime(new Date(2026, 11, 2, 0, 1));
    rerender();

    await waitFor(() => expect(requested.urls).toEqual([`${path}?today=2026-12-01`, `${path}?today=2026-12-02`]));
  });

  it('serves the cached answer on the same day', async () => {
    vi.useFakeTimers({ now: new Date(2026, 11, 2, 9, 0), toFake: ['Date'] });
    const { rerender } = renderHook(useHook, { wrapper: createQueryWrapper(createTestQueryClient()) });
    await waitFor(() => expect(requested.urls).toHaveLength(1));

    vi.setSystemTime(new Date(2026, 11, 2, 23, 59));
    rerender();

    // Give a stray fetch time to start before asserting there was none.
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(requested.urls).toEqual([`${path}?today=2026-12-02`]);
  });
});
