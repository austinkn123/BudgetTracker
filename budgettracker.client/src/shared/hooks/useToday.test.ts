import { act, renderHook } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { useToday } from './useToday';

describe('useToday', () => {
  afterEach(() => vi.useRealTimers());

  it('keeps the same date object when shown again on the same day', () => {
    vi.useFakeTimers({ now: new Date(2026, 11, 2, 9, 0) });
    const { result } = renderHook(useToday);
    const first = result.current;

    vi.setSystemTime(new Date(2026, 11, 2, 23, 0));
    act(() => {
      document.dispatchEvent(new Event('visibilitychange'));
    });

    expect(result.current).toBe(first);
  });

  it('rolls over on a day the clocks change', () => {
    // Clocks go back an hour overnight in the test zone (America/New_York), so this day is 25 hours long.
    vi.useFakeTimers({ now: new Date(2026, 10, 1, 12, 0) });
    const { result } = renderHook(useToday);

    act(() => vi.advanceTimersByTime(13 * 60 * 60_000));

    expect(result.current).toEqual(new Date(2026, 10, 2));
  });
});
