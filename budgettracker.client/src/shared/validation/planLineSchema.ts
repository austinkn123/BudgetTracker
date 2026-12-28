import { z } from 'zod';
import { AMOUNT_TOO_BIG, MAX_AMOUNT } from './amountSchema';

export const planLineSchema = z.object({
  /** null is the guide's line for spending that isn't sorted into a category yet. */
  categoryId: z.number().int().positive('Category is required').nullable(),
  bucket: z.enum(['Core', 'Buffer']),
  cadence: z.enum(['Monthly', 'Annual']),
  amount: z
    .number({ error: 'Type an amount, like 120' })
    .positive('Amount must be greater than 0')
    .max(MAX_AMOUNT, AMOUNT_TOO_BIG),
  isStressFactor: z.boolean(),
  notes: z.string().max(500, 'Notes must be 500 characters or fewer'),
});

export type PlanLineFormData = z.infer<typeof planLineSchema>;
