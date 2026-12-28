import { TooltipProvider } from '@radix-ui/react-tooltip';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';

import type { Category, CategoryUsage, MoneyMap } from '../../shared/types/api';
import CategoriesSection from './CategoriesSection';

const GROCERIES: Category = {
  id: 7,
  userId: 1,
  name: 'Groceries',
  categoryType: 'Expense',
  plaidCategoryPrimary: 'FOOD_AND_DRINK',
};
// Usage puts Groceries in the ranked list (rather than "Never used"), where the row and its
// Delete button live.
const USAGE: CategoryUsage[] = [
  { categoryId: 7, transactionCount: 3, inflowSince: 0, outflowSince: -120 },
];
const usage = vi.hoisted(() => ({ rows: [] as CategoryUsage[] }));

const mutations = vi.hoisted(() => ({
  create: vi.fn(),
  update: vi.fn(),
  remove: vi.fn(),
}));

vi.mock('./hooks/useCategories', () => ({
  useCategories: () => ({ data: [GROCERIES], isLoading: false, error: null }),
}));
vi.mock('./hooks/useCategoryUsage', () => ({
  useCategoryUsage: (since: string) => {
    usageSinceArg.value = since;
    return { data: usage.rows };
  },
}));
// A bank with three whole months of history: the card averages over those, like the plan table.
const MAP = { from: '2026-09-11T00:00:00', months: 12, monthsAveraged: 3 } as MoneyMap;
const usageSinceArg = vi.hoisted(() => ({ value: '' }));
vi.mock('../money-map/hooks/useMoneyMap', () => ({
  useMoneyMap: () => ({ data: MAP }),
}));
vi.mock('../budget-plans/hooks/useBudgetPlans', () => ({
  useBudgetPlans: () => ({ data: [], isLoading: false, error: null }),
}));
vi.mock('./hooks/useCategoryMutations', () => ({
  useCategoryMutations: () => ({
    createCategory: { mutateAsync: mutations.create, isPending: false },
    updateCategory: { mutateAsync: mutations.update, isPending: false },
    deleteCategory: { mutateAsync: mutations.remove, isPending: false },
  }),
}));

// Radix Select relies on pointer-capture and scrollIntoView, which jsdom does not implement.
beforeAll(() => {
  Element.prototype.hasPointerCapture ??= () => false;
  Element.prototype.releasePointerCapture ??= () => undefined;
  Element.prototype.scrollIntoView ??= () => undefined;
});

beforeEach(() => {
  usage.rows = USAGE;
  mutations.create.mockReset().mockResolvedValue(undefined);
  mutations.update.mockReset().mockResolvedValue(undefined);
  mutations.remove.mockReset().mockResolvedValue(undefined);
});

const renderSection = () => {
  const user = userEvent.setup();
  render(
    <CategoriesSection isLoading={false} setStatusMessage={vi.fn()} setStatusError={vi.fn()} />,
    { wrapper: TooltipProvider },
  );
  return user;
};

describe('CategoriesSection', () => {
  it('sends an explicit empty mapping when "No automatic mapping" is chosen', async () => {
    const user = renderSection();

    await user.click(screen.getByRole('button', { name: /^Groceries/ }));
    const dialog = await screen.findByRole('dialog', { name: 'Edit category' });
    const mapping = within(dialog).getByRole('combobox', { name: 'Auto-categorize imports as' });
    expect(mapping).toHaveTextContent('Food and drink');

    await user.click(mapping);
    await user.click(await screen.findByRole('option', { name: 'No automatic mapping' }));
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));

    // '' (clear it), never null/undefined, which the server reads as "not supplied" and preserves.
    await waitFor(() =>
      expect(mutations.update).toHaveBeenCalledExactlyOnceWith({
        id: 7,
        userId: 0,
        name: 'Groceries',
        categoryType: 'Expense',
        plaidCategoryPrimary: '',
      }),
    );
  });

  it('says up front that a category in use must be emptied first, and offers no delete (QA M7)', async () => {
    const user = renderSection();

    await user.click(screen.getByRole('button', { name: 'Delete Groceries' }));

    const dialog = await screen.findByRole('dialog', { name: "Can't delete Groceries yet" });
    expect(dialog).toHaveTextContent(
      'Groceries still has 3 transactions. Move them to another category, then delete it.',
    );
    expect(within(dialog).queryByRole('button', { name: 'Delete' })).not.toBeInTheDocument();
    await user.click(within(dialog).getByRole('button', { name: 'OK' }));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(mutations.remove).not.toHaveBeenCalled();
  });

  it('asks for confirmation before deleting a category nothing uses', async () => {
    usage.rows = [];
    const user = renderSection();

    await user.click(screen.getByRole('button', { name: 'Remove' }));
    const dialog = await screen.findByRole('dialog', { name: 'Delete category?' });
    expect(dialog).toHaveTextContent("Delete Groceries? This can't be undone.");
    await user.click(within(dialog).getByRole('button', { name: 'Delete' }));

    await waitFor(() => expect(mutations.remove).toHaveBeenCalledWith(7));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
  });

  it("shows the server's reason inside the dialog when the delete is refused (QA M7)", async () => {
    usage.rows = [];
    const reason = 'This category is used by rules: "uber". Delete or change those rules first.';
    mutations.remove.mockRejectedValue(Object.assign(new Error('400'), { response: { data: { error: reason } } }));
    const user = renderSection();

    await user.click(screen.getByRole('button', { name: 'Remove' }));
    const dialog = await screen.findByRole('dialog', { name: 'Delete category?' });
    await user.click(within(dialog).getByRole('button', { name: 'Delete' }));

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(reason);
    expect(screen.getByRole('dialog', { name: 'Delete category?' })).toBeInTheDocument();
  });

  it("shows the server's reason inside the dialog when the save is refused, and clears it on reopening", async () => {
    mutations.create.mockRejectedValue({
      isAxiosError: true,
      response: { status: 400, data: { error: 'A category named "Groceries" already exists' } },
    });
    const user = renderSection();

    await user.click(screen.getByRole('button', { name: 'Add category' }));
    await user.type(within(screen.getByRole('dialog')).getByLabelText(/Name/), 'Groceries');
    await user.click(screen.getByRole('button', { name: 'Create' }));

    expect(await within(screen.getByRole('dialog')).findByRole('alert')).toHaveTextContent(
      'A category named "Groceries" already exists',
    );

    await user.click(screen.getByRole('button', { name: 'Cancel' }));
    await user.click(screen.getByRole('button', { name: 'Add category' }));
    expect(within(screen.getByRole('dialog')).queryByRole('alert')).not.toBeInTheDocument();
  });

  it('averages over the same months as the plan table, not always 12', () => {
    renderSection();

    expect(usageSinceArg.value).toBe('2026-09-11');
    // $120 over three months.
    expect(screen.getByRole('button', { name: /^Groceries/ })).toHaveTextContent('$40/mo');
    expect(screen.getByText(/over the last 3 months/)).toBeInTheDocument();
  });
});
