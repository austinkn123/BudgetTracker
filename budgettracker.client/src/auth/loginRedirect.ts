type PageLocation = { pathname: string; search: string; hash: string };

/** Pages that never make sense to return to after signing in. */
const AUTH_PATHS = ['/login', '/signup', '/forgot'];

/** Any origin works: it only tells a path on this app apart from one that leaves it. */
const BASE = 'https://app.invalid';

/** The sign-in page, carrying the page to return to as `next` (Home needs none: signing in lands there). */
export const loginPathFor = ({ pathname, search, hash }: PageLocation): string => {
  const page = `${pathname}${search}${hash}`;
  return page === '/' ? '/login' : `/login?next=${encodeURIComponent(page)}`;
};

/**
 * Where to go after signing in. `next` comes from the URL, so anyone can set it: only a path on this app counts,
 * never another site (`//evil.example`, `/\evil.example`) or an auth page. Anything else goes Home.
 */
export const safeNextPath = (next: string | null): string => {
  if (!next?.startsWith('/')) return '/';

  const url = new URL(next, BASE);
  if (url.origin !== BASE || AUTH_PATHS.includes(url.pathname)) return '/';

  return `${url.pathname}${url.search}${url.hash}`;
};
