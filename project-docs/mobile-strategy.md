# Mobile Strategy

This document captures the mobile strategy for BudgetTracker, including the current state assessment, planned approach, and implementation details.

## Chosen approach: home screen app

**Decision (2027-01-01, Austin):** the site itself is the phone app, installed from the browser. No App Store listing, so
no $99/year Apple account, no review, and one build to deploy.

**Install it**

- **iPhone or iPad:** open the site in Safari, then Share > Add to Home Screen.
- **Android:** open the site in Chrome, then menu > Add to Home screen > Install.

On an iPhone you sign in once more inside the app, because it keeps its own storage, apart from Safari's.

**What makes it installable** (all in `budgettracker.client`)

- `public/manifest.webmanifest`: name, icons, full-screen display, launch colours.
- `public/icon.svg` is the master icon. `icon-192.png` and `icon-512.png` are rendered from it; `icon-maskable-512.png`
  (Android) and `apple-touch-icon.png` (180px, iPhone) are the same without the rounded corners, because the phone cuts
  its own shape. Redraw all four if the SVG changes.
- The `theme-color` tag in `index.html` colours the bar behind the clock. `theme-init.js` and `theme.ts` switch it with
  the theme.
- `installedApp.test.ts` keeps the colours in step with `tokens.ts`. `e2e/home-screen-app.spec.ts` asks Chromium whether
  it would install the site.

**What differs on an iPhone** (`isIosHomeScreenApp()`)

- **Linking a bank.** A bank that signs you in through its own app (Chase, Chime) returns to Safari, which doesn't have
  the app's sign-in or Link session, so the link is lost. The app asks people to link and reconnect in Safari
  (`LinkInSafariNote`). To lift that, save the link token on the server and resume it from there.
- **Export CSV** opens the share sheet (`saveFile.ts`). A download opens a preview with no way back
  ([WebKit 236943](https://bugs.webkit.org/show_bug.cgi?id=236943),
  [290847](https://bugs.webkit.org/show_bug.cgi?id=290847)).

**Left out on purpose**

- **A service worker.** Installing doesn't need one, every screen needs live data, and a cached shell risks running an old
  version after a deploy. Opening the app offline shows the phone's own error. Push notifications would need one.
- **Drawing under the status bar** (`viewport-fit=cover` with `black-translucent`). It breaks layout on iOS 26 and 27
  ([WebKit 301994](https://bugs.webkit.org/show_bug.cgi?id=301994),
  [313800](https://bugs.webkit.org/show_bug.cgi?id=313800)).

**Not tested:** a real iPhone or Android phone. Playwright covers Chromium at phone sizes only.

## Alternatives considered

- **Capacitor** (the earlier plan, never started): wraps this same React build in native iOS and Android shells. Pick it
  only if an App Store or Google Play listing is wanted. It needs Xcode, an Apple developer account, an absolute API
  address in place of `/api`, and Plaid's redirect set up as a universal link.
- **React Native / Expo:** rejected. It means rewriting the whole UI and maintaining two frontends.

## Phone layout (BUD-29, done)

Audited and fixed at 375×667 (iPhone SE 3rd gen) and 390×844 (iPhone 14), in light and dark mode.

**Kept honest by `budgettracker.client/e2e/`** (Playwright, every `/api` call mocked from typed fixtures, no backend):

- `mobile-layout.spec.ts`: every page (plus the Transactions List and Calendar views and Investments' Trades tab) has no horizontal scroll, no cut-off text, and every visible control has at least a 44×44 tap area. Horizontal scroll is measured against `clientWidth`: on a phone, content wider than the screen zooms the page out and `innerWidth` grows with it.
- `mobile-interactions.spec.ts`: the rule, disconnect and budget-plan dialogs fit with their main action reachable, and a transaction row's category picker, suggestion chip and note editor work by touch.
- Run with `npx playwright test` in `budgettracker.client`. CI runs them on every push. `E2E_AUDIT_DIR=<dir>` also writes each page's screenshot and small-tap-target list there.

**What changed:**

- **Tap targets.** The `touch-target` utility (`src/index.css`) gives a control a 44×44 hit area on touch screens (`pointer: coarse`) without changing how it looks. It's on the shared primitives (Button, ToggleGroup, Tabs, Checkbox, Select, InlineSelect, InlineCheckbox, the calendar's days and arrows) and on the custom controls (top nav, transaction-row chips, dashboard disclosure). Text inputs grow to 44px tall on touch screens instead, because inputs can't host `::after`.
- **No truncated text.** Titles, subtitles, payees, category names and select values wrap instead of ending in "…"; amounts stay on one line beside them. A card's header actions drop below its title when both don't fit. Tables (`Table`) stack each row into a labelled block on phones (below `sm`) instead of scrolling sideways. `mobile-layout.spec.ts` fails on any text that's cut off, clamped, spilling out of its box or clipped by a parent.
- **Scrolling option rows.** A ToggleGroup that doesn't fit (e.g. Cash Flow's date range) scrolls sideways and fades the edge with more options past it (`useScrollEdges`).
- **Dialogs.** Never wider than the screen less 1rem each side; the action row wraps.

**Known limits:** CI checks 375px and 390px. 360px and 430px were audited by hand (Dec 2026) with no cut-off text; 320px-wide phones (1st-gen iPhone SE) and tablet layouts aren't covered.
