import { describe, expect, it } from 'vitest';
import type { BudgetPlan } from '../types/api';
import { governingPlan, planMonthLabel, planStatus } from './planStatus';

const plan = (id: number, planMonth: string, isActive = true): BudgetPlan => ({
  id,
  userId: 1,
  name: `Plan ${id}`,
  planMonth,
  netIncomeMonthly: 5000,
  isActive,
  createdAt: '2026-01-01T00:00:00Z',
  entries: [],
});

const OCTOBER = plan(1, '2026-10-01T00:00:00Z');
const DECEMBER = plan(2, '2026-12-01T00:00:00Z');
const JANUARY = plan(3, '2027-01-01T00:00:00Z');
const OFF = plan(4, '2026-11-01T00:00:00Z', false);
const PLANS = [JANUARY, OCTOBER, OFF, DECEMBER];

describe('governingPlan', () => {
  it('is the newest active plan that has started', () => {
    expect(governingPlan(PLANS, new Date(2026, 11, 28))).toBe(DECEMBER);
    expect(governingPlan(PLANS, new Date(2026, 10, 1))).toBe(OCTOBER);
    expect(governingPlan(PLANS, new Date(2027, 2, 1))).toBe(JANUARY);
  });

  it('covers the first moment of its own month, whatever the time zone', () => {
    // The start of December anywhere east of UTC is still November in UTC, where the plan month used to be read.
    expect(governingPlan([DECEMBER], new Date(2026, 11, 1))).toBe(DECEMBER);
  });

  it('is null before any plan has started', () => {
    expect(governingPlan([JANUARY, OFF], new Date(2026, 11, 28))).toBeNull();
  });
});

describe('planStatus', () => {
  it.each([
    ['active', DECEMBER],
    ['upcoming', JANUARY],
    ['past', OCTOBER],
    ['inactive', OFF],
  ])('reads %s in December', (status, subject) => {
    expect(planStatus(subject, PLANS, new Date(2026, 11, 28))).toBe(status);
  });

  it('hands over when the upcoming plan starts', () => {
    const newYear = new Date(2027, 0, 1);
    expect(planStatus(JANUARY, PLANS, newYear)).toBe('active');
    expect(planStatus(DECEMBER, PLANS, newYear)).toBe('past');
  });
});

describe('planMonthLabel', () => {
  it('names the month from an API date or a form value', () => {
    expect(planMonthLabel('2027-01-01T00:00:00Z')).toBe('January 2027');
    expect(planMonthLabel('2027-01')).toBe('January 2027');
  });
});
