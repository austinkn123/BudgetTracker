import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';

import type { PlanPerformance } from '../../../shared/types/api';
import MonthHeader from './MonthHeader';

// QA M1: Dec 10 of 31, rent and electric posted, flexible spending on pace. 75% of the plan is spent on day 10,
// which is right where the plan puts it today, so the bar must not read as running far ahead of the month.
const DECEMBER_10: PlanPerformance = {
  plan: { id: 1, name: 'My budget', planMonth: '2026-12-01T00:00:00' },
  analyzedMonth: '2026-12-01T00:00:00',
  pacing: {
    daysElapsed: 10,
    daysInMonth: 31,
    daysPct: 10 / 31,
    spentPct: 0.7307,
    expectedPct: 0.7306,
    projectedEnd: 3880,
    pacingDelta: 0.0001,
    status: 'OnTrack',
    plannedExpenses: 3880,
    actualExpenses: 2835,
    remaining: 1045,
    perDiemToStay: 24.2,
  },
  byCategory: [],
  byBucket: [],
  income: 3100,
  expenses: 2835,
};

describe('MonthHeader', () => {
  it('marks where spending would be on plan today, not how far the calendar has got', () => {
    render(<MonthHeader month={new Date(2026, 11, 1)} onMonthChange={() => {}} performance={DECEMBER_10} />);

    expect(screen.getByText('On pace')).toBeInTheDocument();
    expect(screen.getByTestId('pace-marker').style.left).toBe('calc(73.06% - 1px)');
  });

  it('keeps the marker on the bar when an annual bill puts the plan past 100% today', () => {
    const annualBill = { ...DECEMBER_10, pacing: { ...DECEMBER_10.pacing, expectedPct: 1.2 } };
    render(<MonthHeader month={new Date(2026, 11, 1)} onMonthChange={() => {}} performance={annualBill} />);

    expect(screen.getByTestId('pace-marker').style.left).toBe('calc(100% - 1px)');
  });
});
