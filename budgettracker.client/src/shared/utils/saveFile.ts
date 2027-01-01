import { downloadBlob } from './downloadBlob';
import { isIosHomeScreenApp } from './isIosHomeScreenApp';

/**
 * Gives the person a file: a download, or the share sheet ("Save to Files") in the iPhone home screen app, where a
 * download opens a preview with no way back to the app (WebKit bugs 236943 and 290847).
 *
 * Resolves false when iOS wants a fresh tap first: it only opens the share sheet shortly after one, and making the
 * file can take longer. Call it again from the next tap with the same file.
 */
export const saveFile = async (blob: Blob, fileName: string): Promise<boolean> => {
  const files = [new File([blob], fileName, { type: blob.type })];
  if (!isIosHomeScreenApp() || !navigator.canShare?.({ files })) {
    downloadBlob(blob, fileName);
    return true;
  }
  try {
    await navigator.share({ files });
  } catch (error) {
    const { name } = error as Error;
    if (name === 'NotAllowedError') return false;
    // AbortError: they closed the share sheet.
    if (name !== 'AbortError') throw error;
  }
  return true;
};
