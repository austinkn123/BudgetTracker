import api from '../api';
import type { BudgetPlan } from '../types/api';
import { localToday } from '../utils/localToday';

export const budgetPlanService = {
  getById: async (id: number): Promise<BudgetPlan> => {
    const response = await api.get<BudgetPlan>(`/budget-plans/${id}`);
    return response.data;
  },

  getCurrentUserBudgetPlans: async (): Promise<BudgetPlan[]> => {
    const response = await api.get<BudgetPlan[]>('/budget-plans');
    return response.data;
  },

  create: async (budgetPlan: Omit<BudgetPlan, 'id'>): Promise<BudgetPlan> => {
    const response = await api.post<BudgetPlan>('/budget-plans', budgetPlan);
    return response.data;
  },

  update: async (id: number, budgetPlan: BudgetPlan): Promise<BudgetPlan> => {
    const response = await api.put<BudgetPlan>(`/budget-plans/${id}`, budgetPlan);
    return response.data;
  },

  /** Deletes the plan. When that leaves none active this month, the server activates the newest other plan in the same write. */
  delete: async (id: number): Promise<void> => {
    await api.delete(`/budget-plans/${id}`, { params: { today: localToday() } });
  },

  /**
   * Makes the plan active in place of the ones it replaces, in one server write: a failure leaves the active plan as it
   * was. A plan for a later month leaves the current one active until it starts.
   */
  activate: async (id: number): Promise<void> => {
    await api.post(`/budget-plans/${id}/activate`, null, { params: { today: localToday() } });
  },
};
