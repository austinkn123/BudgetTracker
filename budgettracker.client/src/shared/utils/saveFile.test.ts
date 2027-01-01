import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { saveFile } from './saveFile';

const download = vi.hoisted(() => vi.fn());
vi.mock('./downloadBlob', () => ({ downloadBlob: download }));

const blob = new Blob(['Date,Payee\r\n'], { type: 'text/csv' });
const share = vi.fn();

/** What `navigator.share` rejects with: an error known by its name. */
const shareError = (name: string) => Object.assign(new Error(name), { name });

describe('saveFile', () => {
  beforeEach(() => {
    vi.resetAllMocks();
    share.mockResolvedValue(undefined);
  });
  afterEach(() => vi.unstubAllGlobals());

  const inHomeScreenApp = (canShare = true) =>
    vi.stubGlobal('navigator', { standalone: true, canShare: () => canShare, share });

  it('downloads in a browser, even one that can share', async () => {
    vi.stubGlobal('navigator', { standalone: false, canShare: () => true, share });

    expect(await saveFile(blob, 'all.csv')).toBe(true);

    expect(download).toHaveBeenCalledWith(blob, 'all.csv');
    expect(share).not.toHaveBeenCalled();
  });

  it('opens the share sheet in the iPhone home screen app, where a download is a dead end', async () => {
    inHomeScreenApp();

    expect(await saveFile(blob, 'all.csv')).toBe(true);

    const [{ files }] = share.mock.calls[0];
    expect(files[0]).toMatchObject({ name: 'all.csv', type: 'text/csv' });
    expect(download).not.toHaveBeenCalled();
  });

  it('downloads when the phone cannot share files', async () => {
    inHomeScreenApp(false);

    expect(await saveFile(blob, 'all.csv')).toBe(true);

    expect(download).toHaveBeenCalledWith(blob, 'all.csv');
  });

  it('asks for another tap when the first one is too old', async () => {
    inHomeScreenApp();
    share.mockRejectedValue(shareError('NotAllowedError'));

    expect(await saveFile(blob, 'all.csv')).toBe(false);
  });

  it('treats a closed share sheet as done', async () => {
    inHomeScreenApp();
    share.mockRejectedValue(shareError('AbortError'));

    expect(await saveFile(blob, 'all.csv')).toBe(true);
  });

  it('reports any other failure', async () => {
    inHomeScreenApp();
    share.mockRejectedValue(shareError('DataError'));

    await expect(saveFile(blob, 'all.csv')).rejects.toThrow('DataError');
  });
});
