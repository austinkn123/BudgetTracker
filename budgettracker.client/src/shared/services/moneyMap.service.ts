import api from '../api';
import type { MoneyMap } from '../types/api';
import { localToday } from '../utils/localToday';

export const moneyMapService = {
  /** `months` is the window the actuals average over, ending with the current month. `today` is the browser's date. */
  get: async (months: number, today: string = localToday()): Promise<MoneyMap> => {
    const response = await api.get<MoneyMap>('/money-map', { params: { months, today } });
    return response.data;
  },
};
