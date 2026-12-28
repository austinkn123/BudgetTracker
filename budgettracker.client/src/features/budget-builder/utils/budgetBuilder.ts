import { format } from 'date-fns';
import { z } from 'zod';
import type { BudgetPlan, BudgetPlanEntry, Category, MoneyMap } from '../../../shared/types/api';
import { USER_STORAGE_KEYS } from '../../../shared/utils/userStorage';
import { UNSORTED_LINE_NAME } from '../../../shared/constants/plan';
import { governingPlan, hasStarted } from '../../../shared/utils/planStatus';

/**
 * The step-by-step budget builder's draft: the active plan's expense lines sorted into three plain-language steps, each
 * with the bank's monthly average beside it. Nothing is saved until toPlan turns the draft back into the plan.
 */

export type StepKey = 'bills' | 'everyday' | 'yearly';

export const ITEM_STEPS: readonly StepKey[] = ['bills', 'everyday', 'yearly'];

/** Each step's name, as the guide lists it. */
export const STEP_NAMES: Record<StepKey, string> = {
  bills: 'Bills you must pay',
  everyday: 'Everyday spending',
  yearly: 'Bills once a year',
};

export interface Item {
  key: string;
  categoryId: number | null;
  name: string;
  /** Yearly for the once-a-year step, monthly otherwise. */
  amount: number;
  /** Ticked items are in the budget; unticked ones stay listed so they can be ticked back. */
  on: boolean;
  /** The bank's monthly average for this category; 0 when there is none. */
  bankMonthly: number;
  /** The plan line this came from. New items have none. */
  entry?: BudgetPlanEntry;
  /**
   * A category named in the guide that doesn't exist yet (categoryId is null until then). It is created only when the
   * budget is saved, so leaving the guide adds nothing.
   */
  newCategory?: boolean;
}

export interface Draft {
  income: number;
  bills: Item[];
  everyday: Item[];
  yearly: Item[];
}

export interface Totals {
  bills: number;
  everyday: number;
  yearly: number;
  left: number;
}

/** Unplanned spending below this a month is not worth offering; it can still be added by hand. */
const MIN_SUGGESTION = 25;

const NEW_PLAN_NAME = 'My budget';

/** The line for spending that has no category yet. */
export const OTHER_NAME = UNSORTED_LINE_NAME;

/**
 * Plaid categories that are must-pay monthly bills, for a first draft built from the bank alone.
 * ponytail: lump-sum yearly bills aren't detected here; the money map's projections could feed the yearly step later.
 */
const BILL_PRIMARIES = new Set(['RENT_AND_UTILITIES', 'LOAN_PAYMENTS']);

export const roundTo10 = (amount: number) => Math.round(amount / 10) * 10;

export const isExpenseCategory = (category: Category) =>
  category.categoryType === 'Expense' || category.categoryType === 'Both';

/** A yearly bill counts as a twelfth of itself each month. */
export const monthlyOf = (item: Item, step: StepKey) => (step === 'yearly' ? item.amount / 12 : item.amount);

/** What the bank suggests for a new item: its monthly average, or a year of it for the once-a-year step. */
const suggest = (bankMonthly: number, step: StepKey) => roundTo10(step === 'yearly' ? bankMonthly * 12 : bankMonthly);

const stepOf = (entry: BudgetPlanEntry): StepKey =>
  entry.cadence === 'Annual' ? 'yearly' : entry.bucket === 'Core' ? 'bills' : 'everyday';

/** Each line's monthly average by category; null is unsorted spending, which a line with no category plans for. */
const bankByCategory = (map: MoneyMap) => new Map(map.lines.map((l) => [l.categoryId, l.actualMonthly] as const));

/**
 * The plan the builder edits: the one in force today, as the money map measures against, else the newest that has
 * started. A plan for a later month is never it, since saving that would leave this month without a budget.
 */
export const pickPlan = (plans: BudgetPlan[], today: Date) =>
  governingPlan(plans, today) ??
  plans
    .filter((p) => hasStarted(p.planMonth, today))
    .sort((a, b) => b.planMonth.localeCompare(a.planMonth))[0] ??
  null;

export const buildDraft = (plan: BudgetPlan | null, map: MoneyMap, categories: Category[]): Draft => {
  const names = new Map(categories.map((c) => [c.id, c.name]));
  const bank = bankByCategory(map);
  const draft: Draft = { income: plan ? plan.netIncomeMonthly : roundTo10(map.actualIncomeMonthly), bills: [], everyday: [], yearly: [] };

  const expenses = (plan?.entries ?? []).filter((e) => e.lineType === 'Expense').sort((a, b) => a.sortOrder - b.sortOrder);
  for (const entry of expenses) {
    draft[stepOf(entry)].push({
      key: `entry-${entry.id}`,
      categoryId: entry.categoryId ?? null,
      name: entry.categoryId ? (names.get(entry.categoryId) ?? 'Other') : OTHER_NAME,
      amount: entry.amount,
      on: true,
      bankMonthly: bank.get(entry.categoryId ?? null) ?? 0,
      entry,
    });
  }

  // Spending the plan doesn't cover yet, biggest first (the server's order). With no plan this IS the draft, so it comes
  // ticked; otherwise it is offered unticked. Unsorted spending is offered too, so the total never undercounts.
  const fresh = plan === null;
  const planned = new Set(expenses.map((e) => e.categoryId ?? null));
  const expenseById = new Map(categories.filter(isExpenseCategory).map((c) => [c.id, c]));
  for (const line of map.lines) {
    // Unsorted spending is kept however small, so the draft never shows more left over than there is.
    if (planned.has(line.categoryId) || (line.categoryId !== null && line.actualMonthly < MIN_SUGGESTION)) continue;
    const category = line.categoryId === null ? null : expenseById.get(line.categoryId);
    if (category === undefined) continue;
    const step: StepKey = fresh && BILL_PRIMARIES.has(category?.plaidCategoryPrimary ?? '') ? 'bills' : 'everyday';
    draft[step].push({
      key: category ? `category-${category.id}` : 'other',
      categoryId: category?.id ?? null,
      name: category?.name ?? OTHER_NAME,
      amount: suggest(line.actualMonthly, step),
      on: fresh,
      bankMonthly: line.actualMonthly,
    });
  }

  return draft;
};

/**
 * How much bank history the averages cover, in words, when it is less than the whole window (a bank linked a few
 * weeks ago); null when the window is full. The server counts whole months, and anything under two as one, so one
 * month is vague.
 */
export const shortHistory = (map: MoneyMap): string | null => {
  const covered = map.monthsAveraged ?? map.months;
  if (covered >= map.months) return null;
  if (covered < 2) return 'a few weeks';
  return `${Math.round(covered)} months`;
};

/**
 * Money a month that came back unsorted beyond what went out unsorted, such as friends paying back by Zelle; 0 when
 * there is none. The draft can't take it off spending by itself (a plan line can't go below zero), so the guide says so.
 */
export const paidBackUnsorted = (map: MoneyMap) => Math.max(0, -(map.unsortedNetMonthly ?? 0));

/** The share of spending in the money map that has a category; 1 when there is none yet. */
export const sortedShare = (map: MoneyMap) => {
  const total = map.lines.reduce((sum, l) => sum + l.actualMonthly, 0);
  const sorted = map.lines.reduce((sum, l) => sum + (l.categoryId === null ? 0 : l.actualMonthly), 0);
  return total > 0 ? sorted / total : 1;
};

export const totals = (draft: Draft): Totals => {
  const sum = (step: StepKey) => draft[step].filter((i) => i.on).reduce((total, i) => total + monthlyOf(i, step), 0);
  const [bills, everyday, yearly] = ITEM_STEPS.map(sum);
  return { bills, everyday, yearly, left: draft.income - bills - everyday - yearly };
};

/**
 * Expense categories that can still be added to a step, most spent first. A category ticked in another step is left out,
 * since budgeting it twice would count its spending twice.
 */
export const addableCategories = (draft: Draft, step: StepKey, categories: Category[], map: MoneyMap) => {
  const taken = new Set([
    ...draft[step].map((i) => i.categoryId),
    ...ITEM_STEPS.flatMap((s) => draft[s].filter((i) => i.on).map((i) => i.categoryId)),
  ]);
  const bank = bankByCategory(map);
  return categories
    .filter((c) => isExpenseCategory(c) && !taken.has(c.id))
    .map((category) => ({ category, bankMonthly: bank.get(category.id) ?? 0 }))
    .sort((a, b) => b.bankMonthly - a.bankMonthly || a.category.name.localeCompare(b.category.name));
};

/** The key addItem gives a category it adds to a step, so the caller can open it straight away. */
export const newItemKey = (step: StepKey, categoryId: number) => `new-${step}-${categoryId}`;

/** Ticks the category's item in the step, adding it at the bank's figure if it isn't listed yet. */
export const addItem = (draft: Draft, step: StepKey, category: Category, bankMonthly: number): Draft => {
  const existing = draft[step].find((i) => i.categoryId === category.id);
  const items = existing
    ? draft[step].map((i) => (i === existing ? { ...i, on: true } : i))
    : [
        ...draft[step],
        {
          key: newItemKey(step, category.id),
          categoryId: category.id,
          name: category.name,
          amount: suggest(bankMonthly, step),
          on: true,
          bankMonthly,
        },
      ];
  return { ...draft, [step]: items };
};

const sameName = (a: string, b: string) => a.toLowerCase() === b.toLowerCase();

/**
 * Adds a category the user names in a step. An item of that name in this step is ticked instead; a name already ticked
 * in another step, or an existing category the step can't offer, is an error, as the server would refuse it on save.
 * Pick existing categories from addableCategories first: this doesn't know their bank figures.
 */
export const addNewItem = (
  draft: Draft,
  step: StepKey,
  name: string,
  categories: Category[],
): { draft: Draft; key: string } | { error: string } => {
  const wanted = name.trim();
  const here = draft[step].find((i) => sameName(i.name, wanted));
  if (here) {
    return { draft: { ...draft, [step]: draft[step].map((i) => (i === here ? { ...i, on: true } : i)) }, key: here.key };
  }

  const elsewhere = ITEM_STEPS.find((s) => draft[s].some((i) => i.on && sameName(i.name, wanted)));
  if (elsewhere) return { error: `"${wanted}" is already in your budget, under ${STEP_NAMES[elsewhere]}.` };

  const existing = categories.find((c) => sameName(c.name, wanted));
  if (existing) return { error: `A category named "${existing.name}" already exists` };

  const key = `new-${step}-named-${wanted.toLowerCase()}`;
  const item: Item = { key, categoryId: null, name: wanted, amount: 0, on: true, bankMonthly: 0, newCategory: true };
  return { draft: { ...draft, [step]: [...draft[step], item] }, key };
};

/** The categories to create before the budget is saved: ticked new names, once each. */
export const newCategoryNames = (draft: Draft): string[] => {
  const names = ITEM_STEPS.flatMap((s) => draft[s].filter((i) => i.on && i.newCategory).map((i) => i.name));
  return names.filter((name, at) => names.findIndex((n) => sameName(n, name)) === at);
};

/** Points the new items at the categories just created for them, matched by name. */
export const linkNewCategories = (draft: Draft, created: Category[]): Draft => {
  const link = (item: Item): Item => {
    const category = item.newCategory ? created.find((c) => sameName(c.name, item.name)) : undefined;
    return category ? { ...item, categoryId: category.id, newCategory: false } : item;
  };
  return { ...draft, bills: draft.bills.map(link), everyday: draft.everyday.map(link), yearly: draft.yearly.map(link) };
};

// ---- Saved drafts: the answers so far, kept in localStorage so a reload or a closed tab doesn't lose them ----

const DRAFT_KEY = USER_STORAGE_KEYS.budgetDraft;

/** The screens a saved draft can reopen on, in the order the builder shows them. */
export const RESUMABLE_SCREENS = ['income', 'bills', 'everyday', 'yearly', 'review'] as const;
export type ResumableScreen = (typeof RESUMABLE_SCREENS)[number];

const itemSchema = z.object({
  key: z.string(),
  categoryId: z.number().nullable(),
  name: z.string(),
  amount: z.number(),
  on: z.boolean(),
  bankMonthly: z.number(),
  // Copied from the plan as the server sent it; the stamp ties the draft to that version of the plan.
  entry: z.custom<BudgetPlanEntry>((value) => typeof value === 'object' && value !== null).optional(),
  newCategory: z.boolean().optional(),
});

const savedDraftSchema = z.object({
  stamp: z.string(),
  screen: z.enum(RESUMABLE_SCREENS),
  draft: z.object({ income: z.number(), bills: z.array(itemSchema), everyday: z.array(itemSchema), yearly: z.array(itemSchema) }),
});

/** Which version of which plan a draft was built from. A plan saved since, here or on the Plan tab, gets a new stamp. */
export const planStamp = (plan: BudgetPlan | null) => (plan ? `${plan.id}:${plan.updatedAt ?? plan.createdAt}` : 'new');

/** The saved screen and answers, or null when there are none for this version of the plan. */
export const readSavedDraft = (stamp: string): { screen: ResumableScreen; draft: Draft } | null => {
  try {
    const saved = savedDraftSchema.safeParse(JSON.parse(window.localStorage.getItem(DRAFT_KEY) ?? 'null'));
    return saved.success && saved.data.stamp === stamp ? { screen: saved.data.screen, draft: saved.data.draft } : null;
  } catch {
    // Storage blocked (private mode) or not JSON: nothing to resume.
    return null;
  }
};

export const writeSavedDraft = (stamp: string, screen: ResumableScreen, draft: Draft) => {
  try {
    window.localStorage.setItem(DRAFT_KEY, JSON.stringify({ stamp, screen, draft }));
  } catch {
    // Ignore quota / private-mode errors; the builder still works, it just won't survive a reload.
  }
};

export const clearSavedDraft = () => {
  try {
    window.localStorage.removeItem(DRAFT_KEY);
  } catch {
    // Same as above.
  }
};

/** Yearly bills (insurance, registration, HOA) are must-pay, like the monthly bills. */
const BUCKET: Record<StepKey, BudgetPlanEntry['bucket']> = { bills: 'Core', everyday: 'Buffer', yearly: 'Core' };

/** Existing lines keep the plan's order; new ones go last, in step order. */
const orderOf = (entry: BudgetPlanEntry) => (entry.id > 0 ? entry.sortOrder : Number.MAX_SAFE_INTEGER);

/**
 * The plan to save. Income lines, line order, and every field the builder doesn't show (notes, stress factor) carry
 * over untouched; an existing line left unticked is dropped, which the server treats as a delete. With no plan, a new
 * active one starts this month.
 */
export const toPlan = (draft: Draft, plan: BudgetPlan | null, now: Date): BudgetPlan => {
  // With no category it would save as the "not sorted yet" line.
  if (newCategoryNames(draft).length > 0) throw new Error('Create the new categories before saving the budget.');
  const createdAt = now.toISOString();
  const income = (plan?.entries ?? []).filter((e) => e.lineType === 'Income');
  const expenses = ITEM_STEPS.flatMap((step) =>
    draft[step]
      .filter((i) => i.on)
      .map(
        (i): BudgetPlanEntry =>
          i.entry
            ? { ...i.entry, amount: i.amount }
            : {
                id: 0,
                budgetPlanId: plan?.id ?? 0,
                categoryId: i.categoryId,
                lineType: 'Expense',
                bucket: BUCKET[step],
                cadence: step === 'yearly' ? 'Annual' : 'Monthly',
                amount: i.amount,
                monthlyEquivalent: monthlyOf(i, step),
                isStressFactor: false,
                notes: null,
                sortOrder: 0,
                createdAt,
              },
      ),
  );
  const entries = [...income, ...expenses]
    .sort((a, b) => orderOf(a) - orderOf(b))
    .map((e, sortOrder) => ({ ...e, sortOrder }));

  return plan
    ? { ...plan, netIncomeMonthly: draft.income, isActive: true, updatedAt: createdAt, entries }
    : {
        id: 0,
        userId: 0,
        name: NEW_PLAN_NAME,
        planMonth: format(now, 'yyyy-MM-01'),
        netIncomeMonthly: draft.income,
        isActive: true,
        createdAt,
        entries,
      };
};
