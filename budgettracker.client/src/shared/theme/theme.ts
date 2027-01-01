/**
 * Theme preference runtime (BUD-17).
 *
 * The visual switch is entirely a token swap — `tailwind.config.ts` emits the
 * light values on `:root` and the dark values on `.dark`, so this module's only
 * job is deciding whether that class is on `<html>` and remembering the choice.
 *
 * Deliberately framework-free so `index.html` can inline the same logic before
 * first paint (see the bootstrap script there) and avoid a light flash.
 */

import { colorTokens, darkColorTokens } from './tokens';

/** What the user picked. `system` defers to the OS setting, and keeps tracking it. */
export type ThemePreference = 'light' | 'dark' | 'system';

/** What actually gets painted once `system` is resolved. */
export type ResolvedTheme = 'light' | 'dark';

export const THEME_STORAGE_KEY = 'bud-theme';

export const THEME_PREFERENCES: readonly ThemePreference[] = ['light', 'dark', 'system'];

const isPreference = (value: unknown): value is ThemePreference =>
  value === 'light' || value === 'dark' || value === 'system';

/** Dark unless the user picked otherwise. */
export const DEFAULT_PREFERENCE: ThemePreference = 'dark';

/** Reads the saved choice. Falls back to {@link DEFAULT_PREFERENCE} when absent or unreadable. */
export const readStoredPreference = (): ThemePreference => {
  try {
    const stored = window.localStorage.getItem(THEME_STORAGE_KEY);
    return isPreference(stored) ? stored : DEFAULT_PREFERENCE;
  } catch {
    // Private mode / blocked storage — the preference just doesn't persist.
    return DEFAULT_PREFERENCE;
  }
};

export const storePreference = (preference: ThemePreference): void => {
  try {
    window.localStorage.setItem(THEME_STORAGE_KEY, preference);
  } catch {
    // Non-fatal: the theme still applies for this session.
  }
};

export const prefersDark = (): boolean =>
  typeof window.matchMedia === 'function' &&
  window.matchMedia('(prefers-color-scheme: dark)').matches;

export const resolveTheme = (preference: ThemePreference): ResolvedTheme =>
  preference === 'system' ? (prefersDark() ? 'dark' : 'light') : preference;

/** The page background of each theme, which the browser and the installed app paint their top bar with. */
export const themeColor = (theme: ResolvedTheme): string =>
  (theme === 'dark' ? darkColorTokens : colorTokens).neutral.background;

/**
 * Applies the resolved theme to `<html>`. The class drives Tailwind's `dark:`
 * variant AND the `.dark` custom-property block, so this single toggle is the
 * whole switch. The `theme-color` tag follows it: installed on a phone, that is the
 * colour behind the clock and battery.
 */
export const applyTheme = (theme: ResolvedTheme): void => {
  document.documentElement.classList.toggle('dark', theme === 'dark');
  document.querySelector('meta[name="theme-color"]')?.setAttribute('content', themeColor(theme));
};
