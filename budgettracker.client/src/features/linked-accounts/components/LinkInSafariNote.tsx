import { isIosHomeScreenApp } from '../../../shared/utils/isIosHomeScreenApp';

/**
 * Shown only in the iPhone home screen app. A bank that signs you in through its own app (Chase, Chime) returns to
 * Safari, which shares neither the sign-in nor the saved Link session with the home screen app, so the link is lost.
 * Started in Safari, it finishes there, and the bank shows up here too.
 */
const LinkInSafariNote = () =>
  isIosHomeScreenApp() ? (
    <p className="text-sm text-ink-muted">
      Open BudgetTracker in Safari to link or reconnect a bank. Some banks can't return to this app to finish. Once
      linked, a bank shows up here too.
    </p>
  ) : null;

export default LinkInSafariNote;
