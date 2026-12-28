import type { QueryClient } from '@tanstack/react-query';

/** Every read whose figures come from transactions. A change to the ledger leaves all of them out of date. */
export const LEDGER_QUERY_KEYS = ['transactions', 'budget-analysis', 'cash-flow', 'money-map'] as const;

/** Refetch what is on screen now, and the rest when it is next shown, after transactions changed. */
export const invalidateLedgerQueries = (queryClient: QueryClient) =>
  Promise.all(LEDGER_QUERY_KEYS.map((key) => queryClient.invalidateQueries({ queryKey: [key] })));
