import { useQuery } from '@tanstack/react-query';
import { format } from 'date-fns';
import { budgetAnalysisService } from '../../../shared/services/budgetAnalysis.service';
import type { BudgetAnalysis } from '../../../shared/types/api';
import { localToday } from '../../../shared/utils/localToday';

export const useBudgetAnalysis = (from: Date, to: Date, trendMonths: number) => {
  const fromKey = format(from, 'yyyy-MM-dd');
  const toKey = format(to, 'yyyy-MM-dd');
  // Pacing depends on the date, so the date is in the key: the first render on a new day reads again.
  const today = localToday();

  return useQuery<BudgetAnalysis, Error>({
    queryKey: ['budget-analysis', fromKey, toKey, trendMonths, today],
    queryFn: () => budgetAnalysisService.getAnalysis(fromKey, toKey, trendMonths, today),
    retry: 1,
  });
};
