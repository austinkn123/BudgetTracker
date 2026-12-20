import { render } from '@testing-library/react';
import { beforeEach, describe, expect, it, vi } from 'vitest';

import PlaidLinkLauncher from './PlaidLinkLauncher';

const link = vi.hoisted(() => ({ ready: false, error: null as ErrorEvent | null, open: vi.fn() }));
vi.mock('react-plaid-link', () => ({
  usePlaidLink: () => ({ ready: link.ready, error: link.error, open: link.open }),
}));

const renderLauncher = () => {
  const handlers = { onSuccess: vi.fn(), onExit: vi.fn(), onLoadError: vi.fn() };
  render(<PlaidLinkLauncher linkToken="link-token" {...handlers} />);
  return handlers;
};

describe('PlaidLinkLauncher', () => {
  beforeEach(() => {
    link.ready = false;
    link.error = null;
    link.open.mockReset();
  });

  it('opens Plaid Link once it is ready', () => {
    link.ready = true;

    const { onLoadError } = renderLauncher();

    expect(link.open).toHaveBeenCalledTimes(1);
    expect(onLoadError).not.toHaveBeenCalled();
  });

  it("reports a Plaid script that couldn't load, which would otherwise never become ready (QA L1)", () => {
    link.error = new ErrorEvent('error');

    const { onLoadError } = renderLauncher();

    expect(onLoadError).toHaveBeenCalledTimes(1);
    expect(link.open).not.toHaveBeenCalled();
  });
});
