import { useMemo } from 'react';
import { format } from 'date-fns';
import { Pencil, Plus, Trash2 } from 'lucide-react';
import { Badge, Button, Card, Table } from '../../../shared/components/ui';
import type { TableColumn } from '../../../shared/components/ui';
import { cn } from '../../../shared/utils/cn';
import type { BudgetPlan, BudgetPlanEntry } from '../../../shared/types/api';
import { currencyPrecise } from '../../../shared/utils/format';
import { UNSORTED_LINE_NAME } from '../../../shared/constants/plan';

type BudgetPlanCardProps = {
  plan: BudgetPlan;
  categoryNameById: Map<number, string>;
  isSwitchingPlan: boolean;
  onAddLine: (planId: number) => void;
  onEditLine: (planId: number, line: BudgetPlanEntry) => void;
  onSwitchActive: (planId: number) => void;
  onEditPlan: (plan: BudgetPlan) => void;
  onDeletePlan: (plan: BudgetPlan) => void;
};

const TILE_ACCENT = {
  success: 'bg-success',
  neutral: 'bg-ink/25',
  primary: 'bg-primary',
} as const;

/**
 * Summary tile for the income/expenses/net row. A thin accent rail plus a
 * large tabular figure reads cleaner than a fully tinted box.
 */
const SummaryTile = ({
  label,
  value,
  tone,
  /** Net swings with its sign; income and expenses keep a fixed tone. */
  signed = false,
}: {
  label: string;
  value: number;
  tone: keyof typeof TILE_ACCENT;
  signed?: boolean;
}) => (
  <div className="flex items-stretch gap-3 rounded-lg bg-background px-4 py-3 ring-1 ring-ink/[0.05]">
    <span className={cn('w-0.5 shrink-0 rounded-full', TILE_ACCENT[tone])} aria-hidden />
    <div>
      <span className="text-2xs font-semibold uppercase tracking-[0.07em] text-ink-muted">
        {label}
      </span>
      <p
        className={cn(
          'numeric mt-0.5 text-lg font-semibold',
          signed ? (value >= 0 ? 'text-success-dark' : 'text-error') : 'text-ink',
        )}
      >
        {currencyPrecise.format(value)}
      </p>
    </div>
  </div>
);

const BudgetPlanCard = ({
  plan,
  categoryNameById,
  isSwitchingPlan,
  onAddLine,
  onEditLine,
  onSwitchActive,
  onEditPlan,
  onDeletePlan,
}: BudgetPlanCardProps) => {
  const [planYear, planMonth] = plan.planMonth.slice(0, 7).split('-').map(Number);
  const planMonthLabel =
    Number.isFinite(planYear) && Number.isFinite(planMonth)
      ? format(new Date(planYear, planMonth - 1, 1), 'MMMM yyyy')
      : plan.planMonth;

  const monthlyIncome = plan.netIncomeMonthly;

  const monthlyExpenses = plan.entries
    .filter((entry) => entry.lineType === 'Expense')
    .reduce((sum, entry) => sum + entry.monthlyEquivalent, 0);

  const monthlyNet = monthlyIncome - monthlyExpenses;

  const sortedEntries = useMemo(
    () => plan.entries.slice().sort((a, b) => a.sortOrder - b.sortOrder),
    [plan.entries],
  );

  const columns: TableColumn<BudgetPlanEntry>[] = useMemo(
    () => [
      {
        key: 'categoryId',
        header: 'Category',
        render: (entry) =>
          entry.categoryId ? (categoryNameById.get(entry.categoryId) ?? 'Unknown') : UNSORTED_LINE_NAME,
      },
      {
        key: 'lineType',
        header: 'Type',
        render: (entry) => (
          <Badge
            label={entry.lineType}
            color={entry.lineType === 'Income' ? 'success' : 'neutral'}
            variant="outline"
          />
        ),
      },
      { key: 'bucket', header: 'Bucket' },
      { key: 'cadence', header: 'Cadence' },
      {
        key: 'amount',
        header: 'Amount',
        align: 'right',
        render: (entry) => (
          <span className="numeric text-sm font-semibold text-ink">{currencyPrecise.format(entry.amount)}</span>
        ),
      },
      {
        key: 'monthlyEquivalent',
        header: 'Per month',
        align: 'right',
        render: (entry) => (
          <span className="numeric">{currencyPrecise.format(entry.monthlyEquivalent)}</span>
        ),
      },
    ],
    [categoryNameById],
  );

  return (
    <Card
      title={
        <span className="flex items-center gap-2">
          {plan.name}
          <Badge
            label={plan.isActive ? 'Active' : 'Inactive'}
            color={plan.isActive ? 'success' : 'neutral'}
          />
        </span>
      }
      subtitle={planMonthLabel}
      actions={
        <div className="flex flex-row flex-wrap justify-end gap-2">
          {!plan.isActive && (
            <Button
              size="sm"
              variant="secondary"
              onClick={() => onSwitchActive(plan.id)}
              disabled={isSwitchingPlan}
            >
              Set active
            </Button>
          )}
          <Button size="sm" variant="ghost" startIcon={<Plus size={16} />} onClick={() => onAddLine(plan.id)}>
            Add line
          </Button>
          <Button size="sm" variant="ghost" startIcon={<Pencil size={16} />} onClick={() => onEditPlan(plan)}>
            Edit
          </Button>
          <Button
            size="sm"
            variant="destructive-ghost"
            startIcon={<Trash2 size={16} />}
            onClick={() => onDeletePlan(plan)}
          >
            Delete
          </Button>
        </div>
      }
    >
      <div className="mb-6 grid grid-cols-1 gap-3 md:grid-cols-3">
        <SummaryTile label="Monthly income" value={monthlyIncome} tone="success" />
        <SummaryTile label="Monthly expenses" value={monthlyExpenses} tone="neutral" />
        <SummaryTile label="Monthly net" value={monthlyNet} tone="primary" signed />
      </div>

      <Table
        columns={columns}
        rows={sortedEntries}
        rowKey={(entry) => entry.id}
        onRowClick={(entry) => onEditLine(plan.id, entry)}
        emptyMessage='No lines yet. Add one for each thing you expect to spend on or earn each month.'
        ariaLabel={`${plan.name} plan entries`}
      />
    </Card>
  );
};

export default BudgetPlanCard;
