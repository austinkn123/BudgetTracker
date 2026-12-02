import type { ReactNode } from 'react';
import { cn } from '../../utils/cn';
import { PHONE_QUERY, useMediaQuery } from '../../hooks/useMediaQuery';
import Skeleton from './Skeleton';

interface TableColumnBase {
  header: ReactNode;
  width?: string | number;
  align?: 'left' | 'center' | 'right';
}

/**
 * Either `key` names a real field of TRow (so `render` may be omitted and the
 * raw value is printed), or it is a synthetic id and `render` is required.
 * Keeps the default cell renderer type-safe without an `any` cast.
 */
export type TableColumn<TRow> =
  | (TableColumnBase & {
      key: Extract<keyof TRow, string>;
      render?: (row: TRow) => ReactNode;
    })
  | (TableColumnBase & { key: string; render: (row: TRow) => ReactNode });

export interface TableProps<TRow> {
  columns: readonly TableColumn<TRow>[];
  rows: readonly TRow[];
  /** `index` is for rows with no unique field of their own; only stable if the rows never reorder. */
  rowKey: (row: TRow, index: number) => string | number;
  onRowClick?: (row: TRow) => void;
  loading?: boolean;
  emptyMessage?: string;
  size?: 'small' | 'medium';
  ariaLabel?: string;
  className?: string;
}

const ALIGN_CLASSES = { left: 'text-left', center: 'text-center', right: 'text-right' } as const;
const HEADER_TEXT = 'text-2xs font-semibold uppercase tracking-[0.07em] text-ink-muted';

const renderCell = <TRow,>(column: TableColumn<TRow>, row: TRow): ReactNode => {
  if (column.render) return column.render(row);
  // Safe: this branch is only reachable when `key` is a real keyof TRow.
  return String(row[column.key as keyof TRow] ?? '');
};

/**
 * Phones get each row as a block instead of a sideways-scrolling table, so no column hides off
 * screen: the first column leads, and every other column follows as a label and its value.
 */
const StackedRows = <TRow,>({
  columns,
  rows,
  rowKey,
  onRowClick,
  loading,
  emptyMessage,
  ariaLabel,
  className,
}: Required<Pick<TableProps<TRow>, 'columns' | 'rows' | 'rowKey' | 'loading' | 'emptyMessage'>> &
  Pick<TableProps<TRow>, 'onRowClick' | 'ariaLabel' | 'className'>) => {
  const [lead, ...rest] = columns;

  if (loading) {
    return (
      <div className={cn('-mx-6 space-y-3 border-t border-border-subtle px-6 pt-3', className)}>
        {Array.from({ length: 3 }, (_, index) => (
          <Skeleton key={index} height={56} />
        ))}
      </div>
    );
  }
  if (rows.length === 0) {
    return (
      <p className={cn('-mx-6 border-t border-border-subtle px-6 py-10 text-center text-sm text-ink-muted', className)}>
        {emptyMessage}
      </p>
    );
  }

  return (
    <ul aria-label={ariaLabel} className={cn('-mx-6 border-t border-border-subtle', className)}>
      {rows.map((row, index) => (
        <li
          key={rowKey(row, index)}
          onClick={onRowClick ? () => onRowClick(row) : undefined}
          className={cn(
            'border-b border-border-subtle px-6 py-3 last:border-b-0',
            onRowClick && 'cursor-pointer transition-colors duration-120 hover:bg-primary/[0.03]',
          )}
        >
          <div className="break-words text-sm font-medium text-ink">{renderCell(lead, row)}</div>
          {rest.length > 0 && (
            <dl className="mt-2 grid grid-cols-2 gap-x-4 gap-y-2.5">
              {rest.map((column) => (
                <div key={column.key} className="min-w-0">
                  <dt className={HEADER_TEXT}>{column.header}</dt>
                  <dd className="numeric mt-0.5 break-words text-sm text-ink">{renderCell(column, row)}</dd>
                </div>
              ))}
            </dl>
          )}
        </li>
      ))}
    </ul>
  );
};

/** Data table (BUD-20): semantic markup, subtle row rules, compact density. Stacks into blocks on phones. */
const Table = <TRow,>({
  columns,
  rows,
  rowKey,
  onRowClick,
  loading = false,
  emptyMessage = 'No data',
  size = 'small',
  ariaLabel,
  className,
}: TableProps<TRow>) => {
  const isPhone = useMediaQuery(PHONE_QUERY);
  const cellPadding = size === 'small' ? 'px-4 py-3' : 'px-4 py-4';

  if (isPhone) {
    return (
      <StackedRows
        columns={columns}
        rows={rows}
        rowKey={rowKey}
        onRowClick={onRowClick}
        loading={loading}
        emptyMessage={emptyMessage}
        ariaLabel={ariaLabel}
        className={className}
      />
    );
  }

  return (
    <div className={cn('-mx-6 overflow-x-auto', className)}>
      <table aria-label={ariaLabel} className="w-full border-collapse text-sm numeric">
        <thead>
          <tr className="bg-background/60">
            {columns.map((column) => (
              <th
                key={column.key}
                scope="col"
                style={{ width: column.width }}
                className={cn(
                  'px-4 py-2.5',
                  'whitespace-nowrap border-y border-border-subtle',
                  HEADER_TEXT,
                  ALIGN_CLASSES[column.align ?? 'left'],
                )}
              >
                {column.header}
              </th>
            ))}
          </tr>
        </thead>

        <tbody>
          {loading ? (
            Array.from({ length: 3 }, (_, rowIndex) => (
              <tr key={`skeleton-${rowIndex}`} className="border-b border-border-subtle">
                {columns.map((column) => (
                  <td key={column.key} className={cellPadding}>
                    <Skeleton />
                  </td>
                ))}
              </tr>
            ))
          ) : rows.length === 0 ? (
            <tr>
              <td colSpan={columns.length} className="py-10 text-center">
                <p className="text-sm text-ink-muted">{emptyMessage}</p>
              </td>
            </tr>
          ) : (
            rows.map((row, index) => (
              <tr
                key={rowKey(row, index)}
                onClick={onRowClick ? () => onRowClick(row) : undefined}
                className={cn(
                  'border-b border-border-subtle last:border-b-0',
                  onRowClick && 'cursor-pointer transition-colors duration-120 hover:bg-primary/[0.03]',
                )}
              >
                {columns.map((column) => (
                  <td
                    key={column.key}
                    className={cn(cellPadding, 'text-ink', ALIGN_CLASSES[column.align ?? 'left'])}
                  >
                    {renderCell(column, row)}
                  </td>
                ))}
              </tr>
            ))
          )}
        </tbody>
      </table>
    </div>
  );
};

export default Table;
