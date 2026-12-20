import { render, screen, within } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';

import BudgetPlanDialog from './BudgetPlanDialog';

const initialValues = { name: 'Current', planMonth: '2026-12', netIncomeMonthly: 5000, isActive: true };

describe('BudgetPlanDialog (QA M6)', () => {
  it('shows a save error inside the dialog, where it is not hidden behind the modal', () => {
    render(
      <BudgetPlanDialog
        open
        mode="add"
        initialValues={initialValues}
        isSaving={false}
        error='A budget plan named "Current" already exists for this month'
        onClose={vi.fn()}
        onSave={vi.fn()}
      />,
    );

    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByRole('alert')).toHaveTextContent(
      'A budget plan named "Current" already exists for this month',
    );
  });

  it('shows no alert without an error', () => {
    render(
      <BudgetPlanDialog
        open
        mode="add"
        initialValues={initialValues}
        isSaving={false}
        onClose={vi.fn()}
        onSave={vi.fn()}
      />,
    );

    expect(within(screen.getByRole('dialog')).queryByRole('alert')).not.toBeInTheDocument();
  });
});
