import { useMemo, useState } from 'react';
import { ResponsiveContainer, Sankey } from 'recharts';
import type { MoneyMapLine } from '../../../shared/types/api';
import { Card, ToggleGroup } from '../../../shared/components/ui';
import { cssVar } from '../../../shared/theme/tokens';
import { currency, percent } from '../../../shared/utils/format';
import { cn } from '../../../shared/utils/cn';
import { PHONE_QUERY, useMediaQuery } from '../../../shared/hooks/useMediaQuery';
import { planFlow } from '../utils/moneyMap';
import type { FlowGroup } from '../utils/moneyMap';

interface FlowNode {
  name: string;
  amount: number;
  color: string;
  /** Group nodes caption their share of pay under the name. */
  share?: number;
}

interface FlowLink {
  source: number;
  target: number;
  value: number;
}

const HEIGHT = 520;
/** Leaf labels get 230px of right margin; longer names are cut and keep the full text in a tooltip. */
const MAX_LEAF_CHARS = 28;

const GROUP_STYLE: Record<FlowGroup['key'], { color: string }> = {
  mustPay: { color: cssVar('primary') },
  flexible: { color: cssVar('secondary') },
  saving: { color: cssVar('success') },
};

/** Paychecks → must-pay / flexible / saving → each plan line. Band width is dollars per month. */
const buildSankey = (groups: FlowGroup[], income: number) => {
  const nodes: FlowNode[] = [{ name: 'Paychecks', amount: income, color: cssVar('ink-muted') }];
  const links: FlowLink[] = [];
  const add = (node: FlowNode, from: number) => {
    links.push({ source: from, target: nodes.push(node) - 1, value: node.amount });
    return nodes.length - 1;
  };
  for (const group of groups) {
    const { color } = GROUP_STYLE[group.key];
    const groupIndex = add({ name: group.label, amount: group.amount, color, share: group.share }, 0);
    for (const line of group.lines) add({ name: line.name, amount: line.amount, color }, groupIndex);
  }
  return { nodes, links };
};

const shorten = (name: string) => (name.length > MAX_LEAF_CHARS ? `${name.slice(0, MAX_LEAF_CHARS - 1).trimEnd()}…` : name);

interface NodeShapeProps {
  x: number;
  y: number;
  width: number;
  height: number;
  payload: FlowNode & { depth: number };
}

const NodeShape = ({ x, y, width, height, payload }: NodeShapeProps) => {
  const ink = cssVar('ink');
  const muted = cssVar('ink-muted');
  const mid = y + height / 2;
  if (payload.depth === 0)
    return (
      <g>
        <rect x={x} y={y} width={width} height={height} rx={3} fill={payload.color} />
        <text x={x - 10} y={mid - 8} textAnchor="end" fontSize={14} fontWeight={600} fill={ink}>{payload.name}</text>
        <text x={x - 10} y={mid + 10} textAnchor="end" fontSize={12} fill={muted}>{currency.format(payload.amount)} a month</text>
      </g>
    );
  if (payload.share !== undefined)
    return (
      <g>
        <rect x={x} y={y} width={width} height={height} rx={3} fill={payload.color} />
        <text x={x + width + 10} y={y + 16} fontSize={14} fontWeight={600} fill={ink}>{payload.name}</text>
        <text x={x + width + 10} y={y + 33} fontSize={12} fill={muted}>
          {currency.format(payload.amount)} · {Math.round(payload.share * 100)}%
        </text>
      </g>
    );
  return (
    <g>
      <rect x={x} y={y} width={width} height={Math.max(height, 2)} rx={2} fill={payload.color} />
      <text x={x + width + 10} y={mid} dominantBaseline="middle" fontSize={12} fill={ink}>
        <title>{payload.name}</title>
        <tspan fontWeight={500}>{shorten(payload.name)}</tspan>
        <tspan fill={muted}>{`  ${currency.format(payload.amount)}`}</tspan>
      </text>
    </g>
  );
};

interface LinkShapeProps {
  sourceX: number;
  targetX: number;
  sourceY: number;
  targetY: number;
  sourceControlX: number;
  targetControlX: number;
  linkWidth: number;
  payload: { target: FlowNode };
}

const LinkShape = ({ sourceX, targetX, sourceY, targetY, sourceControlX, targetControlX, linkWidth, payload }: LinkShapeProps) => (
  <path
    d={`M${sourceX},${sourceY} C${sourceControlX},${sourceY} ${targetControlX},${targetY} ${targetX},${targetY}`}
    fill="none"
    stroke={payload.target.color}
    strokeOpacity={0.35}
    strokeWidth={linkWidth}
  />
);

/** A group's lines step from its own color toward white, largest (and darkest) first. */
const shade = (color: string, index: number, count: number) =>
  count > 1 ? `color-mix(in srgb, ${color}, white ${Math.round((index / (count - 1)) * 65)}%)` : color;

const lineShare = (amount: number, income: number) => (income > 0 && amount / income < 0.01 ? '<1%' : percent(income > 0 ? amount / income : 0));

/**
 * One bar for all of pay, a segment per plan line, then the same lines listed by group. Picking a line dims the
 * rest so even a sliver is easy to find. Phones always get this (the Sankey's side labels need ~360px of margin).
 */
const SplitBar = ({ groups, income, compact }: { groups: FlowGroup[]; income: number; compact: boolean }) => {
  const [picked, setPicked] = useState<string | null>(null);
  const rows = groups.map((group) => ({
    group,
    lines: group.lines.map((line, i) => ({
      ...line,
      id: `${group.key}:${line.name}`,
      color: shade(GROUP_STYLE[group.key].color, i, group.lines.length),
    })),
  }));
  const dim = (id: string) => picked !== null && picked !== id;

  return (
    <div>
      <p className="flex items-baseline gap-2">
        <span className="numeric text-2xl font-bold text-ink">{currency.format(income)}</span>
        <span className="text-sm text-ink-muted">of pay a month</span>
      </p>
      {/* Inline flex and colors: segment widths are dollars and shades are computed, which no utility class can express. */}
      <div className="mt-3 flex h-7 gap-0.5 overflow-hidden rounded-md" aria-hidden>
        {rows.flatMap(({ lines }) =>
          lines.map((line) => (
            <div
              key={line.id}
              className={cn('min-w-[3px] transition-opacity duration-120', dim(line.id) && 'opacity-25')}
              style={{ flex: `${line.amount} 1 0`, background: line.color }}
            />
          )),
        )}
      </div>
      <div className="mt-1.5 flex gap-0.5 text-[11px] text-ink-muted" aria-hidden>
        {groups.map((group) => (
          <div
            key={group.key}
            className="truncate whitespace-nowrap border-t-2 pt-1"
            style={{ flex: `${group.amount} 1 0`, borderColor: GROUP_STYLE[group.key].color }}
          >
            {compact && group.share < 0.2 ? percent(group.share) : `${group.label} ${percent(group.share)}`}
          </div>
        ))}
      </div>
      <div className={cn('mt-5 grid gap-5', !compact && 'md:grid-cols-3 md:gap-8')}>
        {rows.map(({ group, lines }) => (
          <section key={group.key} aria-label={group.label}>
            <div className="mb-1.5 flex items-baseline justify-between gap-3 text-xs">
              <span className="font-bold uppercase tracking-wide" style={{ color: GROUP_STYLE[group.key].color }}>
                {group.label}
              </span>
              <span className="numeric text-ink-muted">
                <span className="font-semibold text-ink">{currency.format(group.amount)}</span> · {percent(group.share)}
              </span>
            </div>
            <ul className="divide-y divide-border-subtle">
              {lines.map((line) => (
                <li key={line.id}>
                  <button
                    type="button"
                    aria-pressed={picked === line.id}
                    onClick={() => setPicked(picked === line.id ? null : line.id)}
                    className={cn(
                      'focus-ring [@media(pointer:coarse)]:min-h-11 -mx-2 grid w-[calc(100%+1rem)] grid-cols-[12px_1fr_auto_2.5rem] items-center gap-2.5 rounded px-2 py-2 text-left text-sm transition-opacity duration-120',
                      picked === line.id && 'bg-ink/5',
                      dim(line.id) && 'opacity-25',
                    )}
                  >
                    <span className="h-3 w-3 rounded-sm" style={{ background: line.color }} aria-hidden />
                    <span className="min-w-0 break-words text-ink">{line.name}</span>
                    <span className="numeric whitespace-nowrap text-ink">{currency.format(line.amount)}</span>
                    <span className="numeric text-right text-xs text-ink-muted">{lineShare(line.amount, income)}</span>
                  </button>
                </li>
              ))}
            </ul>
          </section>
        ))}
      </div>
    </div>
  );
};

type View = 'flow' | 'split';
const VIEWS = [
  { value: 'flow', label: 'Flow' },
  { value: 'split', label: 'Split' },
] as const;

interface MoneyFlowProps {
  lines: MoneyMapLine[];
  income: number;
}

const MoneyFlow = ({ lines, income }: MoneyFlowProps) => {
  const isPhone = useMediaQuery(PHONE_QUERY);
  const groups = useMemo(() => planFlow(lines, income), [lines, income]);
  const sankey = useMemo(() => buildSankey(groups, income), [groups, income]);
  const [view, setView] = useState<View>('flow');
  const split = isPhone || view === 'split';

  return (
    <Card
      title="Where a normal month’s pay goes"
      subtitle={
        isPhone
          ? 'The plan, per month. Tap a line to find it.'
          : split
          ? 'The plan, per month, with yearly bills spread across 12. Pick a line to find it in the bar.'
          : 'The plan. A band’s width is dollars per month; yearly bills are spread across 12 months.'
      }
      actions={isPhone ? undefined : <ToggleGroup<View> value={view} onChange={setView} options={VIEWS} ariaLabel="Chart view" />}
    >
      {split ? (
        <SplitBar groups={groups} income={income} compact={isPhone} />
      ) : (
        <div style={{ height: HEIGHT }}>
          <ResponsiveContainer width="100%" height="100%">
            <Sankey
              data={sankey}
              sort={false}
              nodeWidth={12}
              nodePadding={14}
              margin={{ top: 8, right: 230, bottom: 8, left: 130 }}
              node={(props) => <NodeShape {...(props as unknown as NodeShapeProps)} />}
              link={(props) => <LinkShape {...(props as unknown as LinkShapeProps)} />}
            />
          </ResponsiveContainer>
        </div>
      )}
    </Card>
  );
};

export default MoneyFlow;
