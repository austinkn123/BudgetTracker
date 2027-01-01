import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { beforeEach, describe, expect, it } from 'vitest';
import { applyTheme } from './theme';
import { colorTokens, darkColorTokens } from './tokens';

/** Files the phone reads before any of our code runs, so they repeat token values by hand. These keep them in step. */
const clientFile = (path: string) => readFileSync(join(__dirname, '..', '..', '..', path), 'utf8');

const darkPage = darkColorTokens.neutral.background;
const lightPage = colorTokens.neutral.background;

describe('installed app colours', () => {
  it('starts on the dark page background, the default theme', () => {
    const manifest = JSON.parse(clientFile('public/manifest.webmanifest'));
    expect(manifest).toMatchObject({ background_color: darkPage, theme_color: darkPage });
    expect(clientFile('index.html')).toContain(`<meta name="theme-color" content="${darkPage}" />`);
  });

  it('paints the light page background before the app loads when light is saved', () => {
    expect(clientFile('public/theme-init.js')).toContain(`'${lightPage}'`);
  });

  it('draws the icon in the brand colour', () => {
    expect(clientFile('public/icon.svg')).toContain(`fill="${colorTokens.primary.main}"`);
  });
});

describe('applyTheme', () => {
  beforeEach(() => {
    document.head.innerHTML = '<meta name="theme-color" content="" />';
  });

  it.each([
    ['dark', darkPage],
    ['light', lightPage],
  ] as const)('matches the status bar to the %s page', (theme, color) => {
    applyTheme(theme);
    expect(document.querySelector('meta[name="theme-color"]')).toHaveAttribute('content', color);
  });
});
