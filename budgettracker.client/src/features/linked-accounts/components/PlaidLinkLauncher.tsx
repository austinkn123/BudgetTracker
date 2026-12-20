import { useEffect } from 'react';
import { usePlaidLink } from 'react-plaid-link';

interface PlaidLinkLauncherProps {
  /** Token returned by /api/plaid/link-token. When set, the Plaid Link UI auto-opens. */
  linkToken: string;
  onSuccess: (publicToken: string) => void;
  onExit: () => void;
  /**
   * Plaid's script couldn't load (offline, a content blocker on cdn.plaid.com). Link never becomes ready then, so
   * without this the caller would wait forever. react-plaid-link keeps the failure for the page's lifetime, so only a
   * reload tries again.
   */
  onLoadError: () => void;
  /** The page URL after a bank's OAuth redirect; resumes the saved Link session (/plaid-oauth). */
  receivedRedirectUri?: string;
}

/**
 * Headless adapter around react-plaid-link's usePlaidLink. Auto-opens the Plaid Link UI
 * as soon as <see cref="linkToken"/> becomes available and forwards the resulting
 * public_token (or exit) back to the parent.
 */
const PlaidLinkLauncher = ({
  linkToken,
  onSuccess,
  onExit,
  onLoadError,
  receivedRedirectUri,
}: PlaidLinkLauncherProps) => {
  const { open, ready, error } = usePlaidLink({
    token: linkToken,
    receivedRedirectUri,
    onSuccess: (publicToken) => onSuccess(publicToken),
    onExit: () => onExit(),
  });

  useEffect(() => {
    if (ready) {
      open();
    }
  }, [ready, open]);

  useEffect(() => {
    if (error) {
      onLoadError();
    }
  }, [error, onLoadError]);

  return null;
};

export default PlaidLinkLauncher;
