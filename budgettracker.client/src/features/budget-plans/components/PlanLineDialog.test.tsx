import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';

import type { Category } from '../../../shared/types/api';
import type { PlanLineFormData } from '../../../shared/validation/planLineSchema';
import PlanLineDialog from './PlanLineDialog';

const category = (id: number, name: string, categoryType: Category['categoryType']): Category => ({
  id,
  userId: 1,
  name,
  categoryType,
});

const CATEGORIES = [category(1, 'Paycheck', 'Income'), category(2, 'Groceries', 'Expense')];

const LINE: PlanLineFormData = {
  categoryId: 2,
  bucket: 'Core',
  cadence: 'Monthly',
  amount: 400,
  isStressFactor: false,
  notes: '',
};

const setup = (initialValues: PlanLineFormData, error?: string) => {
  const onSave = vi.fn();
  render(
    <PlanLineDialog
      open
      mode="edit"
      initialValues={initialValues}
      categories={CATEGORIES}
      isSaving={false}
      error={error}
      onClose={vi.fn()}
      onSave={onSave}
    />,
  );
  return { onSave, user: userEvent.setup() };
};

const retype = async (user: ReturnType<typeof userEvent.setup>, amount: string) => {
  const input = screen.getByLabelText(/Amount/);
  await user.clear(input);
  await user.type(input, amount);
  await user.click(screen.getByRole('button', { name: 'Save' }));
};

describe('PlanLineDialog', () => {
  it("edits the guide's line for unsorted spending, which has no category", async () => {
    const { onSave, user } = setup({ ...LINE, categoryId: null, amount: 250 });

    expect(screen.getByLabelText(/Category/)).toHaveTextContent('Other / not sorted yet');
    await retype(user, '300');

    await waitFor(() => expect(onSave).toHaveBeenCalledWith(expect.objectContaining({ categoryId: null, amount: 300 })));
  });

  it("shows the line's own category even when it isn't a spending one", () => {
    setup({ ...LINE, categoryId: 1 });

    expect(screen.getByLabelText(/Category/)).toHaveTextContent('Paycheck');
  });

  it.each([
    ['100000000000000000', 'That amount is too big'],
    ['0', 'Amount must be greater than 0'],
  ])('refuses %s before the server has to', async (amount, message) => {
    const { onSave, user } = setup(LINE);

    await retype(user, amount);

    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(onSave).not.toHaveBeenCalled();
  });

  it('shows a save error inside the dialog, where it is not hidden behind the modal', () => {
    setup(LINE, 'The plan was deleted');

    expect(within(screen.getByRole('dialog')).getByRole('alert')).toHaveTextContent('The plan was deleted');
  });
});
