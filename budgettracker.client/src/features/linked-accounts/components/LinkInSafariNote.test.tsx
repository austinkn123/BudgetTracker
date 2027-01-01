import { render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';

import LinkInSafariNote from './LinkInSafariNote';

describe('LinkInSafariNote', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('sends someone in the iPhone home screen app to Safari to link a bank', () => {
    vi.stubGlobal('navigator', { standalone: true });
    render(<LinkInSafariNote />);
    expect(screen.getByText(/Open BudgetTracker in Safari to link or reconnect a bank/)).toBeInTheDocument();
  });

  it.each([{ standalone: false }, {}])('says nothing in a browser (%o)', (browser) => {
    vi.stubGlobal('navigator', browser);
    const { container } = render(<LinkInSafariNote />);
    expect(container).toBeEmptyDOMElement();
  });
});
