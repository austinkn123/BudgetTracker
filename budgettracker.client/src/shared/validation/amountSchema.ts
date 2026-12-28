import { z } from 'zod';

/** The most the server stores for a plan amount. */
export const MAX_AMOUNT = 10_000_000;
export const AMOUNT_TOO_BIG = 'That amount is too big';

/** One money amount typed by hand. An empty number input arrives as NaN, which fails the type check. */
export const amountSchema = z.object({
  amount: z
    .number({ error: 'Type an amount, like 120' })
    .min(0, "The amount can't be below $0")
    .max(MAX_AMOUNT, AMOUNT_TOO_BIG),
});

export type AmountFormData = z.infer<typeof amountSchema>;
