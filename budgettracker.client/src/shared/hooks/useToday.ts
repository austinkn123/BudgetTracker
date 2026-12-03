import { useEffect, useState } from 'react';
import { addDays, isSameDay, startOfDay } from 'date-fns';

/**
 * Today's local date (at midnight), kept current while the page stays open: it changes at midnight, and when a tab
 * or phone that slept through midnight is shown again (a sleeping phone runs no timers). The same date keeps the
 * same object, so it is safe in dependency lists.
 */
export const useToday = (): Date => {
  const [today, setToday] = useState(() => startOfDay(new Date()));

  useEffect(() => {
    const check = () => setToday((current) => (isSameDay(current, new Date()) ? current : startOfDay(new Date())));

    // A second past midnight, so the check can't land a hair early and still see the old date.
    const timer = setTimeout(check, addDays(today, 1).getTime() - Date.now() + 1000);
    document.addEventListener('visibilitychange', check);
    window.addEventListener('focus', check);
    // A page restored from the back-forward cache.
    window.addEventListener('pageshow', check);
    return () => {
      clearTimeout(timer);
      document.removeEventListener('visibilitychange', check);
      window.removeEventListener('focus', check);
      window.removeEventListener('pageshow', check);
    };
  }, [today]);

  return today;
};
