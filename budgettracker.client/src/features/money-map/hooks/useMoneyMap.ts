import { keepPreviousData, useQuery } from '@tanstack/react-query';
import { moneyMapService } from '../../../shared/services/moneyMap.service';
import type { MoneyMap } from '../../../shared/types/api';
import { localToday } from '../../../shared/utils/localToday';

export const useMoneyMap = (months: number) => {
  // The answer depends on the date (the averaging window, bills ahead), so the date is in the key: the first render on
  // a new day reads again instead of serving yesterday's.
  const today = localToday();
  return useQuery<MoneyMap, Error>({
    queryKey: ['money-map', months, today],
    queryFn: () => moneyMapService.get(months, today),
    retry: 1,
    // A new day keeps the last figures up while the new ones load, instead of dropping back to a skeleton.
    placeholderData: keepPreviousData,
  });
};
