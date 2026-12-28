import { format } from 'date-fns';
import type { BudgetPlan } from '../types/api';

/**
 * Months are compared as `yyyy-MM` text. Parsing a plan month reads it as UTC, so east of UTC a plan would not count
 * for its own first month.
 */
const monthOf = (date: Date) => format(date, 'yyyy-MM');
const planMonthOf = (plan: BudgetPlan) => plan.planMonth.slice(0, 7);

/** "January 2027", from a plan's month or a form's `yyyy-MM`. */
export const planMonthLabel = (planMonth: string): string => {
  const [year, month] = planMonth.slice(0, 7).split('-').map(Number);
  return Number.isFinite(year) && Number.isFinite(month) ? format(new Date(year, month - 1, 1), 'MMMM yyyy') : planMonth;
};

/** Whether a plan for this month (`yyyy-MM…`) has taken effect by `today`. */
export const hasStarted = (planMonth: string, today: Date): boolean => planMonth.slice(0, 7) <= monthOf(today);

/**
 * The plan in force in `month`. Plans roll forward, so it is the newest active plan dated that month or earlier: the
 * rule the server measures every figure with.
 */
export const governingPlan = (plans: readonly BudgetPlan[], month: Date): BudgetPlan | null =>
  plans
    .filter((p) => p.isActive && hasStarted(p.planMonth, month))
    .sort((a, b) => planMonthOf(b).localeCompare(planMonthOf(a)))[0] ?? null;

/**
 * - `active`: in force now
 * - `upcoming`: takes over when its month starts
 * - `past`: was in force until a newer plan started; it still explains its own months
 * - `inactive`: never in force
 */
export type PlanStatus = 'active' | 'upcoming' | 'past' | 'inactive';

export const planStatus = (plan: BudgetPlan, plans: readonly BudgetPlan[], today: Date): PlanStatus => {
  if (!plan.isActive) return 'inactive';
  if (!hasStarted(plan.planMonth, today)) return 'upcoming';
  return governingPlan(plans, today)?.id === plan.id ? 'active' : 'past';
};
