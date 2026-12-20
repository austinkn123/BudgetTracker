import { describe, expect, it } from 'vitest';
import { loginPathFor, safeNextPath } from './loginRedirect';

describe('loginPathFor', () => {
  it('carries the page, its query and hash in next', () => {
    expect(loginPathFor({ pathname: '/transactions', search: '?q=rent', hash: '#top' })).toBe(
      '/login?next=%2Ftransactions%3Fq%3Drent%23top',
    );
  });

  it('adds nothing for Home, where signing in lands anyway', () => {
    expect(loginPathFor({ pathname: '/', search: '', hash: '' })).toBe('/login');
  });
});

describe('safeNextPath', () => {
  it.each(['/transactions', '/budget/guide?step=2', '/plaid-oauth?oauth_state_id=abc', '/settings#categories'])(
    'keeps the app path %s',
    (next) => {
      expect(safeNextPath(next)).toBe(next);
    },
  );

  it.each([
    [null],
    [''],
    ['transactions'],
    ['//evil.example'],
    ['/\\evil.example'],
    ['https://evil.example/transactions'],
    ['javascript:alert(1)'],
    ['/login'],
    ['/login?next=%2Ftransactions'],
    ['/signup'],
    ['/forgot'],
  ])('sends %s to Home instead', (next) => {
    expect(safeNextPath(next)).toBe('/');
  });
});
