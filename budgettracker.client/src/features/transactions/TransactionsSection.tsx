import { useMemo, useState } from 'react';
import { endOfMonth, isSameMonth, startOfDay, startOfMonth } from 'date-fns';
import { Button, Card, ErrorState, InlineSelect, Skeleton, ToggleGroup } from '../../shared/components/ui';
import { useTransactions } from './hooks/useTransactions';
import { useTransactionFeed } from './hooks/useTransactionFeed';
import { useTransactionSummary } from './hooks/useTransactionSummary';
import { useTransactionReview } from './hooks/useTransactionReview';
import { useCategories } from '../categories/hooks/useCategories';
import { useBudgetPlans } from '../budget-plans/hooks/useBudgetPlans';
import { useBudgetAnalysis } from '../dashboard/hooks/useBudgetAnalysis';
import { usePlaidConnections } from '../linked-accounts/hooks/usePlaidConnections';
import type { UseQueryResult } from '@tanstack/react-query';
import type { TransactionQuery } from '../../shared/services/transaction.service';
import type { BudgetPlan, Category, Transaction } from '../../shared/types/api';
import MonthHeader from './components/MonthHeader';
import PayeeReview from './components/PayeeReview';
import PlanGroupedView from './components/PlanGroupedView';
import TransactionFeed from './components/TransactionFeed';
import TransactionTable from './components/TransactionTable';
import ExportCsvButton from './components/ExportCsvButton';
import TransactionFilters from './components/TransactionFilters';
import {
  accountOptionsFrom,
  buildCalendarQuery,
  buildFeedQuery,
  buildListQuery,
  resolveAccountFilter,
  type TransactionStatusFilter,
} from './utils/transactionFilters';
import { groupByPlan } from './utils/planGrouping';
import { buildTransactionDaySummaries, getTransactionDaySummary } from './utils/transactionGroups';

// Stable fallbacks, so a read that has no data yet doesn't hand every memo a new array each render.
const EMPTY: Transaction[] = [];
const EMPTY_CATEGORIES: Category[] = [];
const EMPTY_PLANS: BudgetPlan[] = [];

type Read = Pick<UseQueryResult<unknown>, 'isError' | 'data' | 'isFetching' | 'refetch'>;

/** The reads that failed and have nothing cached to fall back on. */
const failedReads = (...reads: Read[]) => reads.filter((r) => r.isError && r.data === undefined);

/** One error for a view, whose Try again refetches only the reads that failed. */
const RetryReads = ({ title, failed }: { title: string; failed: Read[] }) => (
  <ErrorState
    title={title}
    onRetry={() => failed.forEach((r) => void r.refetch())}
    isRetrying={failed.some((r) => r.isFetching)}
  />
);

type TransactionsSectionProps = {
  isLoading: boolean;
  setStatusMessage: (msg: string | null) => void;
  setStatusError: (msg: string | null) => void;
};

// 'review' is the payee backlog, reached from the "need a category" button rather than the toggle.
type ViewMode = 'plan' | 'list' | 'calendar' | 'review';

const VIEW_OPTIONS = [
  { value: 'plan' as const, label: 'Plan' },
  { value: 'list' as const, label: 'List' },
  { value: 'calendar' as const, label: 'Calendar' },
];

const TransactionsSection = ({
  isLoading,
  setStatusMessage,
  setStatusError,
}: TransactionsSectionProps) => {
  const [view, setView] = useState<ViewMode>('plan');
  const [status, setStatus] = useState<TransactionStatusFilter>('all');
  const [search, setSearch] = useState('');
  // Null is "All accounts". Read through `account` below, never directly: see resolveAccountFilter.
  const [selectedAccount, setSelectedAccount] = useState<string | null>(null);
  const [month, setMonth] = useState(() => startOfMonth(new Date()));
  const [selectedDate, setSelectedDate] = useState(() => startOfDay(new Date()));
  // Which way the last month step went, so the results slide in from that side.
  const [monthStep, setMonthStep] = useState<'next' | 'prev' | null>(null);

  const monthStart = useMemo(() => startOfMonth(month), [month]);
  const monthEnd = useMemo(() => endOfMonth(month), [month]);

  // Three reads, each sized to its view, and none of them the whole ledger in one response.
  //
  // The List view is a search tool over all history: a newest-first feed, paged as you scroll, that
  // carries the status chip, the search box and the account filter but not the month. Changing any
  // of them starts it over.
  //
  // The Plan view is a reckoning: its buckets have to add up to the same month the header reports
  // from the server analysis, which knows nothing about the chips. Feeding it the filtered slice
  // produced contradictory totals with no visible cause, since the chips are not even rendered in
  // Plan view.
  //
  // The Calendar tints its grid, so it reads exactly the days the grid draws.
  // Read-only share of the Settings page connections cache (same hook, same query key) so we can
  // resolve a Plaid account mask for each imported row, whichever institution it came from, and
  // offer the account filter.
  const { data: connections } = usePlaidConnections();

  const accountOptions = useMemo(() => accountOptionsFrom(connections), [connections]);
  // A disconnected bank's account drops out of the options, and the filter falls back to all
  // accounts rather than leaving an empty feed with no visible cause.
  const account = resolveAccountFilter(selectedAccount, accountOptions);

  const feedQuery = useMemo<TransactionQuery>(
    () => buildFeedQuery(status, search, account),
    [status, search, account],
  );

  const planQuery = useMemo<TransactionQuery>(
    () => buildListQuery('all', '', monthStart, monthEnd),
    [monthStart, monthEnd],
  );

  // The calendar follows the selected day's month, which can sit in an outside day of the grid.
  const calendarQuery = useMemo<TransactionQuery>(
    () => buildCalendarQuery(selectedDate),
    [selectedDate],
  );

  const feed = useTransactionFeed(feedQuery, { enabled: view === 'list' });
  // Only the Plan view reads these rows: the month header reads the analysis, the counts the
  // summary, and governingPlan the plans.
  const planRows = useTransactions(planQuery, { enabled: view === 'plan' });
  const calendarRows = useTransactions(calendarQuery, { enabled: view === 'calendar' });
  // The payee backlog is every uncategorized row, any date: bounded by its filter, not by time.
  const backlogRows = useTransactions({ uncategorized: true }, { enabled: view === 'review' });
  const { data: summary } = useTransactionSummary();
  const categoriesQuery = useCategories();
  const budgetPlansQuery = useBudgetPlans();

  // Analysis now follows the requested window, so this is the plan-vs-actual for the month on screen.
  const analysisQuery = useBudgetAnalysis(monthStart, monthEnd, 3);

  const { data: planTransactions = EMPTY } = planRows;
  const { data: calendarTransactions = EMPTY } = calendarRows;
  const { data: backlogTransactions = EMPTY } = backlogRows;
  const { data: categories = EMPTY_CATEGORIES } = categoriesQuery;
  const { data: budgetPlans = EMPTY_PLANS } = budgetPlansQuery;
  const { data: analysis } = analysisQuery;

  // A failed read must never fall back to an empty list: the Plan view would then total every
  // line at $0, and the month header would say no plan governs the month. Each view instead shows
  // what failed, with Try again, until the reads it needs are in.
  const planFailures = failedReads(planRows, budgetPlansQuery, categoriesQuery);
  const calendarFailures = failedReads(calendarRows, categoriesQuery);
  const backlogFailures = failedReads(backlogRows, categoriesQuery);

  const maskByPlaidAccountId = useMemo(
    () =>
      new Map(
        (connections ?? []).flatMap((c) =>
          c.accounts.map((a) => [a.plaidAccountId, a.mask] as const),
        ),
      ),
    [connections],
  );

  // Selection is scoped to the rows actually on screen, so the hook is told which set that is.
  // Calendar has no checkboxes, so it selects nothing.
  const visibleTransactions = useMemo(() => {
    if (view === 'plan') return planTransactions;
    if (view === 'list') return feed.transactions;
    return [];
  }, [view, planTransactions, feed.transactions]);

  const review = useTransactionReview(visibleTransactions, setStatusMessage, setStatusError);

  const categoryNames = useMemo(
    () => new Map(categories.map((c) => [c.id, c.name])),
    [categories],
  );

  const categoryOptions = useMemo(
    () => categories.map((c) => ({ value: c.id, label: c.name })),
    [categories],
  );

  // The plan governing the month on screen: plans roll forward, so it is the newest active plan
  // dated on or before it — the same rule BudgetAnalysisManager applies server-side.
  const governingPlan = useMemo(() => {
    const candidates = budgetPlans
      .filter((p) => p.isActive && new Date(p.planMonth) <= monthStart)
      .sort((a, b) => new Date(b.planMonth).getTime() - new Date(a.planMonth).getTime());
    return candidates[0] ?? null;
  }, [budgetPlans, monthStart]);

  const grouping = useMemo(
    () =>
      groupByPlan(
        planTransactions,
        governingPlan,
        categoryNames,
        analysis?.planMonth?.byCategory,
      ),
    [planTransactions, governingPlan, categoryNames, analysis],
  );

  // Counted server-side across the whole ledger rather than the month on screen, so the number
  // does not shift as you browse — it is the size of the backlog, not of this page.
  const uncategorizedCount = summary?.uncategorizedCount ?? 0;

  const daySummaries = useMemo(
    () => buildTransactionDaySummaries(calendarTransactions),
    [calendarTransactions],
  );
  const selectedDaySummary = useMemo(
    () => getTransactionDaySummary(daySummaries, selectedDate),
    [daySummaries, selectedDate],
  );

  const handleMonthChange = (next: Date) => {
    if (!isSameMonth(next, month)) setMonthStep(next > month ? 'next' : 'prev');
    setMonth(next);
    // Keep the calendar's selection inside the month being reviewed.
    setSelectedDate(isSameMonth(next, new Date()) ? startOfDay(new Date()) : next);
  };

  const rowProps = {
    categories,
    maskByPlaidAccountId,
    selectedIds: review.selectedIds,
    onToggleSelected: review.toggleSelected,
    onCategoryChange: review.setCategoryFor,
    onNotesChange: review.setNotesFor,
    isBusy: review.isBusy,
  };

  if (isLoading) {
    return (
      <div className="flex flex-col gap-5" aria-busy>
        <Skeleton width={240} height={36} className="rounded-md" />
        <Card padding="none">
          <div className="divide-y divide-border-subtle">
            {Array.from({ length: 8 }, (_, i) => (
              <div key={i} className="flex items-center gap-4 px-4 py-3">
                <Skeleton width={56} height={12} />
                <Skeleton width={`${30 + ((i * 13) % 25)}%`} height={12} />
                <Skeleton width={110} height={24} className="ml-auto rounded-md" />
                <Skeleton width={72} height={12} />
              </div>
            ))}
          </div>
        </Card>
      </div>
    );
  }

  return (
    <div className="flex flex-col gap-5">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <ToggleGroup
          value={view}
          onChange={(next) => {
            setMonthStep(null);
            setView(next);
          }}
          options={VIEW_OPTIONS}
          ariaLabel="Transactions view"
          className="shrink-0" // keep every tab visible; the button wraps below instead
        />
        {uncategorizedCount > 0 && (
          <Button
            variant={view === 'review' ? 'primary' : 'secondary'}
            size="sm"
            onClick={() => {
              setMonthStep(null);
              setView(view === 'review' ? 'plan' : 'review');
            }}
          >
            {uncategorizedCount} need a category
          </Button>
        )}
      </div>

      {/* The backlog and the List feed span every month, so a month header would only mislead. */}
      {view !== 'review' && view !== 'list' && (
        <MonthHeader
          month={monthStart}
          onMonthChange={handleMonthChange}
          performance={analysis?.planMonth ?? null}
          performanceError={
            analysisQuery.isError && !analysis
              ? { onRetry: () => void analysisQuery.refetch(), isRetrying: analysisQuery.isFetching }
              : null
          }
        />
      )}

      {review.selectedIds.size > 0 && (
        <Card padding="sm" className="animate-rise-in">
          <div className="flex flex-col gap-2.5 sm:flex-row sm:items-center sm:justify-between">
            <span className="text-sm font-medium text-ink">
              {review.selectedIds.size} selected
            </span>
            <div className="flex items-center gap-2.5">
              <div className="w-56">
                {/* Action mode: applies a pick to the selection and resets, so every option
                    fires — "Uncategorized" included, which clears the category. */}
                <InlineSelect
                  mode="action"
                  onChange={(categoryId) => review.setCategoryForSelected(categoryId)}
                  options={categoryOptions}
                  emptyOptionLabel="Uncategorized"
                  placeholder="Set category…"
                  ariaLabel="Set category for selected transactions"
                  valueAs="number"
                  disabled={review.isBusy}
                />
              </div>
              <Button variant="ghost" size="sm" onClick={review.clearSelection}>
                Clear
              </Button>
            </div>
          </div>
        </Card>
      )}

      {/* Remounts per view (crossfade) and, for Plan, per month (directional slide). The calendar
          keeps its mount across months: its own month buttons live inside it and would lose focus.
          The List feed and the backlog are not month-scoped, so a month change must not remount them. */}
      <div
        key={view === 'plan' ? `${view}-${monthStart.getTime()}` : view}
        className={
          view !== 'plan' || monthStep === null
            ? 'animate-fade-in'
            : monthStep === 'next'
              ? 'animate-slide-in-right-sm'
              : 'animate-slide-in-left-sm'
        }
      >
        {view === 'plan' &&
          (planFailures.length > 0 ? (
            <RetryReads title="Couldn't load this month's transactions" failed={planFailures} />
          ) : (
            <PlanGroupedView grouping={grouping} {...rowProps} />
          ))}

        {view === 'review' && backlogFailures.length > 0 && (
          <RetryReads title="Couldn't load the transactions that need a category" failed={backlogFailures} />
        )}

        {view === 'review' && backlogFailures.length === 0 && (
          <PayeeReview
            transactions={backlogTransactions}
            categoryOptions={categoryOptions}
            onCategorize={review.setCategoryForIds}
            isBusy={review.isBusy}
          />
        )}

        {view === 'list' && (
          <div className="flex flex-col gap-4">
            <TransactionFilters
              status={status}
              onStatusChange={setStatus}
              search={search}
              onSearchChange={setSearch}
              uncategorizedCount={uncategorizedCount}
              account={account}
              onAccountChange={setSelectedAccount}
              accountOptions={accountOptions}
            />
            <div className="flex justify-end">
              <ExportCsvButton query={feedQuery} />
            </div>
            <TransactionFeed
              transactions={feed.transactions}
              isLoading={feed.isLoading}
              isError={feed.isError}
              hasNextPage={feed.hasNextPage}
              isFetchingNextPage={feed.isFetchingNextPage}
              isFetchNextPageError={feed.isFetchNextPageError}
              fetchNextPage={() => void feed.fetchNextPage()}
              onRetry={() => void (feed.isFetchNextPageError ? feed.fetchNextPage() : feed.refetch())}
              allSelected={
                feed.transactions.length > 0 &&
                review.selectedIds.size === feed.transactions.length
              }
              onToggleAll={review.toggleAll}
              isFiltered={Object.keys(feedQuery).length > 0}
              rowProps={rowProps}
            />
          </div>
        )}

        {view === 'calendar' && calendarFailures.length > 0 && (
          <RetryReads title="Couldn't load this month's transactions" failed={calendarFailures} />
        )}

        {view === 'calendar' && calendarFailures.length === 0 && (
          <Card padding="none">
            <TransactionTable
              categories={categories}
              daySummaries={daySummaries}
              selectedDate={selectedDate}
              selectedDaySummary={selectedDaySummary}
              maskByPlaidAccountId={maskByPlaidAccountId}
              onDateChange={setSelectedDate}
              onMonthChange={(next) => handleMonthChange(startOfMonth(next))}
              onRowClick={() => undefined}
            />
          </Card>
        )}
      </div>
    </div>
  );
};

export default TransactionsSection;
