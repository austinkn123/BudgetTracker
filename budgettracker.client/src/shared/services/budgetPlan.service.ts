import api from '../api';
import type { BudgetPlan } from '../types/api';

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

  /** Deletes the plan. When it was the only active plan, the server activates the newest other plan in the same write. */
  delete: async (id: number): Promise<void> => {
    await api.delete(`/budget-plans/${id}`);
  },

  /** Makes the plan the only active plan, in one server write: a failure leaves the active plan as it was. */
  activate: async (id: number): Promise<void> => {
    await api.post(`/budget-plans/${id}/activate`);
  },
};
