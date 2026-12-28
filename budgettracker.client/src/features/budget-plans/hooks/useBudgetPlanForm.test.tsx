import { act, renderHook, waitFor } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';

import { budgetPlanService } from '../../../shared/services/budgetPlan.service';
import type { BudgetPlan, BudgetPlanEntry } from '../../../shared/types/api';
import { createQueryWrapper, createTestQueryClient } from '../../../test/renderWithQueryClient';
import { useBudgetPlanForm } from './useBudgetPlanForm';

vi.mock('../../../shared/services/budgetPlan.service', () => ({
  budgetPlanService: { update: vi.fn() },
}));
const service = vi.mocked(budgetPlanService);

const UNSORTED: BudgetPlanEntry = {
  id: 5,
  budgetPlanId: 1,
  categoryId: null,
  lineType: 'Expense',
  bucket: 'Buffer',
  cadence: 'Monthly',
  amount: 250,
  monthlyEquivalent: 250,
  isStressFactor: false,
  notes: null,
  sortOrder: 10,
  createdAt: '2026-12-01T00:00:00Z',
  updatedAt: '2026-12-01T00:00:00Z',
};
const PLAN: BudgetPlan = {
  id: 1,
  userId: 1,
  name: 'My budget',
  planMonth: '2026-12-01',
  netIncomeMonthly: 5000,
  isActive: true,
  createdAt: '2026-12-01T00:00:00Z',
  entries: [UNSORTED],
};

const setup = () => {
  const status = { message: vi.fn(), error: vi.fn() };
  const { result } = renderHook(() => useBudgetPlanForm([PLAN], [], status.message, status.error), {
    wrapper: createQueryWrapper(createTestQueryClient()),
  });
  return { result, status };
};

beforeEach(() => {
  service.update.mockReset().mockResolvedValue(PLAN);
});

describe('useBudgetPlanForm', () => {
  it('keeps a line without a category uncategorized when it is edited', async () => {
    const { result } = setup();

    act(() => result.current.openForEdit(1, UNSORTED));
    expect(result.current.initialValues.categoryId).toBeNull();
    act(() => result.current.save({ ...result.current.initialValues, amount: 300 }));

    await waitFor(() => expect(result.current.dialogOpen).toBe(false));
    expect(service.update).toHaveBeenCalledWith(
      1,
      expect.objectContaining({ entries: [expect.objectContaining({ id: 5, categoryId: null, amount: 300 })] }),
    );
  });

  it('keeps the dialog open with the reason when the save fails, and forgets it on reopening', async () => {
    service.update.mockRejectedValue({
      isAxiosError: true,
      response: { status: 400, data: { error: 'Budget plan not found' } },
    });
    const { result, status } = setup();

    act(() => result.current.openForEdit(1, UNSORTED));
    act(() => result.current.save(result.current.initialValues));

    await waitFor(() => expect(result.current.dialogError).toBe('Budget plan not found'));
    expect(result.current.dialogOpen).toBe(true);
    expect(status.error).not.toHaveBeenCalled();

    act(() => result.current.openForEdit(1, UNSORTED));
    expect(result.current.dialogError).toBeNull();
  });
});
