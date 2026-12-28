import type { ReactNode } from 'react';
import { act, renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { beforeEach, describe, expect, it, vi } from 'vitest';

import type { BudgetPlan } from '../../../shared/types/api';
import { useBudgetPlanManagement } from './useBudgetPlanManagement';

const service = vi.hoisted(() => ({
  create: vi.fn(),
  update: vi.fn(),
  delete: vi.fn(),
  activate: vi.fn(),
}));
vi.mock('../../../shared/services/budgetPlan.service', () => ({ budgetPlanService: service }));

const plan = (id: number, isActive: boolean, name = `Plan ${id}`): BudgetPlan => ({
  id,
  userId: 1,
  name,
  planMonth: '2026-12-01',
  netIncomeMonthly: 5000,
  isActive,
  createdAt: '2026-12-01T00:00:00Z',
  entries: [],
});

const serverError = (error: string) => Object.assign(new Error('400'), { response: { data: { error } } });

const DUPLICATE = 'A budget plan named "Current" already exists for this month';

const setup = (plans: BudgetPlan[]) => {
  const queryClient = new QueryClient({ defaultOptions: { mutations: { retry: false } } });
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
  );
  const status = { message: vi.fn(), error: vi.fn() };
  const view = renderHook(() => useBudgetPlanManagement(plans, status.message, status.error), { wrapper });
  return { ...view, status };
};

const values = (isActive: boolean, name = 'New plan') => ({
  name,
  planMonth: '2026-12',
  netIncomeMonthly: 5000,
  isActive,
});

describe('useBudgetPlanManagement (QA M6)', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    service.update.mockResolvedValue(undefined);
    service.delete.mockResolvedValue(undefined);
    service.activate.mockResolvedValue(undefined);
  });

  it('adds an active plan by creating it, then activating it in one call', async () => {
    service.create.mockResolvedValue(plan(9, false, 'New plan'));
    const { result } = setup([plan(1, true)]);

    act(() => result.current.openForAdd());
    await act(() => result.current.savePlan(values(true)));

    expect(service.create).toHaveBeenCalledWith(expect.objectContaining({ name: 'New plan', isActive: false }));
    expect(service.activate).toHaveBeenCalledWith(9);
    expect(service.update).not.toHaveBeenCalled();
    expect(result.current.dialogOpen).toBe(false);
  });

  it('leaves the active plan alone and shows the error in the dialog when the create fails', async () => {
    service.create.mockRejectedValue(serverError(DUPLICATE));
    const { result, status } = setup([plan(1, true, 'Current')]);

    act(() => result.current.openForAdd());
    await act(async () => {
      await result.current.savePlan(values(true, 'Current')).catch(() => undefined);
    });

    expect(service.update).not.toHaveBeenCalled();
    expect(service.activate).not.toHaveBeenCalled();
    expect(result.current.dialogOpen).toBe(true);
    expect(result.current.dialogError).toBe(DUPLICATE);
    expect(status.error).not.toHaveBeenCalledWith(DUPLICATE);
  });

  it('clears the dialog error when the dialog opens again', async () => {
    service.create.mockRejectedValue(serverError(DUPLICATE));
    const { result } = setup([plan(1, true, 'Current')]);

    act(() => result.current.openForAdd());
    await act(async () => {
      await result.current.savePlan(values(true, 'Current')).catch(() => undefined);
    });
    act(() => result.current.closeDialog());
    act(() => result.current.openForAdd());

    expect(result.current.dialogError).toBeNull();
  });

  it('keeps the new plan and says so when it was created but could not be made active', async () => {
    service.create.mockResolvedValue(plan(9, false, 'New plan'));
    service.activate.mockRejectedValue(new Error('network'));
    const { result, status } = setup([plan(1, true)]);

    act(() => result.current.openForAdd());
    await act(() => result.current.savePlan(values(true)));

    expect(result.current.dialogOpen).toBe(false);
    expect(status.error).toHaveBeenLastCalledWith(
      "Budget plan created, but it couldn't be made active. Use Set active on its card.",
    );
  });

  it('saves an edit without touching other plans, then activates the plan when it was ticked', async () => {
    const editing = plan(2, false);
    const { result } = setup([plan(1, true), editing]);

    act(() => result.current.openForEdit(editing));
    await act(() => result.current.savePlan(values(true, 'Renamed')));

    expect(service.update).toHaveBeenCalledTimes(1);
    expect(service.update).toHaveBeenCalledWith(2, expect.objectContaining({ name: 'Renamed', isActive: false }));
    expect(service.activate).toHaveBeenCalledWith(2);
  });

  it('does not call activate when the edited plan is already the only active plan', async () => {
    const editing = plan(1, true);
    const { result } = setup([editing, plan(2, false)]);

    act(() => result.current.openForEdit(editing));
    await act(() => result.current.savePlan(values(true, 'Renamed')));

    expect(service.update).toHaveBeenCalledWith(1, expect.objectContaining({ isActive: true }));
    expect(service.activate).not.toHaveBeenCalled();
  });

  it('switches the active plan with one activate call', async () => {
    const { result } = setup([plan(1, true), plan(2, false)]);

    await act(() => result.current.switchActivePlan(2));

    expect(service.activate).toHaveBeenCalledWith(2);
    expect(service.update).not.toHaveBeenCalled();
  });

  it('deletes the active plan with one call and leaves picking the next active plan to the server', async () => {
    const { result } = setup([plan(1, true), plan(2, false)]);

    await act(() => result.current.deletePlan(1));

    expect(service.delete).toHaveBeenCalledWith(1);
    expect(service.update).not.toHaveBeenCalled();
    expect(service.activate).not.toHaveBeenCalled();
  });

  it('shows a delete failure inside the open dialog', async () => {
    service.delete.mockRejectedValue(serverError('Budget plan not found'));
    const editing = plan(2, false);
    const { result } = setup([plan(1, true), editing]);

    act(() => result.current.openForEdit(editing));
    await act(async () => {
      await result.current.deletePlan().catch(() => undefined);
    });

    await waitFor(() => expect(result.current.dialogError).toBe('Budget plan not found'));
    expect(result.current.dialogOpen).toBe(true);
  });

  describe('with a plan for a later month', () => {
    const upcoming = { ...plan(2, true, 'New year'), planMonth: '2999-01-01' };

    it('calls the plan in force active, and the later one upcoming', () => {
      const { result } = setup([upcoming, plan(1, true, 'Current')]);

      expect(result.current.activePlan?.name).toBe('Current');
      expect(result.current.statusOf(upcoming)).toBe('upcoming');
    });

    it('says when a later plan takes over instead of that it is active now', async () => {
      const { result, status } = setup([plan(1, true), { ...upcoming, isActive: false }]);

      await act(() => result.current.switchActivePlan(2));

      expect(service.activate).toHaveBeenCalledWith(2);
      expect(status.message).toHaveBeenLastCalledWith('New year takes over in January 2999.');
    });

    it('activates an edited plan again when its month moved, since another plan may be active there', async () => {
      const { result } = setup([plan(1, true), upcoming]);

      act(() => result.current.openForEdit(upcoming));
      expect(result.current.initialValues.isActive).toBe(true);
      await act(() => result.current.savePlan(values(true, 'New year')));

      expect(service.activate).toHaveBeenCalledWith(2);
    });
  });

  it('renames a past plan without making it active or dropping it from its own months', async () => {
    const past = { ...plan(1, true, 'Autumn'), planMonth: '2026-10-01' };
    const { result } = setup([plan(2, true), past]);

    act(() => result.current.openForEdit(past));
    expect(result.current.initialValues.isActive).toBe(false);
    await act(() => result.current.savePlan({ ...values(false, 'Fall'), planMonth: '2026-10' }));

    expect(service.update).toHaveBeenCalledWith(1, expect.objectContaining({ name: 'Fall', isActive: true }));
    expect(service.activate).not.toHaveBeenCalled();
  });
});
