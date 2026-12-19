/**
 * localStorage keys that hold one person's data. Sign-out removes all of them, so any new key that does must be added
 * here. Device settings such as the theme are not listed: they stay.
 */
export const USER_STORAGE_KEYS = {
  budgetDraft: 'bt:budget-builder:draft',
  plaidLink: 'plaid-link',
} as const;

export const clearUserStorage = () => {
  try {
    Object.values(USER_STORAGE_KEYS).forEach((key) => window.localStorage.removeItem(key));
  } catch {
    // Storage blocked (private mode): nothing was saved either.
  }
};
