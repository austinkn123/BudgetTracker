import api from '../api';
import type { BudgetAnalysis } from '../types/api';
import { localToday } from '../utils/localToday';

export const budgetAnalysisService = {
  /**
   * `from`/`to` are date-only strings (yyyy-MM-dd); `to` is inclusive of its whole day.
   * `trendMonths` controls the per-category trend window. `today` is the browser's date.
   */
  getAnalysis: async (from: string, to: string, trendMonths: number, today: string = localToday()): Promise<BudgetAnalysis> => {
    const response = await api.get<BudgetAnalysis>('/budget-analysis', {
      params: { from, to, trendMonths, today },
    });
    return response.data;
  },
};
