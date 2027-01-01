/**
 * True in the app added to an iPhone or iPad home screen. Only iOS has `navigator.standalone`, and only there does the
 * installed app differ from the browser: its own storage, no way back from a file preview, and links from other apps
 * open in Safari instead of it. Android's installed app shares all of that with Chrome, so it is false there.
 */
export const isIosHomeScreenApp = (): boolean =>
  (navigator as Navigator & { standalone?: boolean }).standalone === true;
