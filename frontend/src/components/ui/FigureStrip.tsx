import { useId, useState, type CSSProperties, type ReactNode } from 'react'
import { useLingui } from '@lingui/react/macro'
import { Link } from 'react-router-dom'
import { Skeleton, VisuallyHidden } from '@mantine/core'
import { formatNumber, formatSignedPercent } from '../../format'
import { IconArrowRight, IconInfoCircle, IconX, type Icon } from '../../lib/icons'
import { SignalStatus, type SignalStatusInfo } from '../../pages/discover/SignalStatus'
import { ProgressBar } from './ProgressBar'
import { Tooltip } from './Tooltip'

interface FigureBase {
  label: string
  /** A count, formatted here, or a value the caller already formatted (a duration, a percentage, "3 / 1"). */
  value: number | ReactNode
  /** Only coloured while non-zero: an empty "Failed" is good news and should not look like a warning. */
  tone?: 'ok' | 'warn' | 'danger' | 'info'
  /** Whether a formatted value stands for nothing, so it greys out like a zero count does. */
  zero?: boolean
  /** Change against the previous period as a fraction (0.12 prints +12%), as a chip beside the value. */
  delta?: number
  /** A dimmed line under the label, for a related count the figure does not headline. */
  hint?: ReactNode
  /** What the label means, in plain words, as a tooltip on the label. */
  tip?: string
  /** A small graphic beside the value and label, such as the mascot. */
  mark?: ReactNode
  /** The short verb a cell with a target shows on hover ("Show series"), also read after its label. */
  action?: string
  /** The target is a filter that is on: the cell stays tinted with "Showing" and a cross. */
  active?: boolean
  /**
   * The part of a whole this count is, as a bar at the cell's foot. Pass it while loading too, with
   * any numbers, so the strip keeps the bar's room from the start.
   */
  share?: { value: number; total: number }
  /**
   * For a cell about a part of the app that is fine or not: its icon and label stand over the number with
   * the state at the far end, and `hint` says what the number counts. A loading strip leaves the state out.
   */
  status?: { icon: Icon; signal: SignalStatusInfo }
}

/** What pressing the cell does: go somewhere (`to`, a real link) or act on the page (`onPress`), never both. */
type FigureTarget = { to?: string; onPress?: undefined } | { to?: undefined; onPress?: () => void }

export type Figure = FigureBase & FigureTarget

/**
 * A row of labelled counts in one ruled strip, the operational counterpart of the hero figures.
 * `flush` drops the strip's own border and surface for when it already sits inside a panel.
 * `loading` keeps the labels and blanks the numbers, so a count never reads as zero before it arrives.
 * `deltaLabel` names what the deltas compare against; it is the chips' tooltip.
 * A figure with a target is a link or a button. A zero has nothing behind it, so it stays plain text
 * unless its filter is on, and so does every cell while loading.
 */
export function FigureStrip({
  figures,
  flush,
  loading,
  deltaLabel,
  className,
}: {
  figures: Figure[]
  flush?: boolean
  loading?: boolean
  deltaLabel?: string
  className?: string
}) {
  const isZero = (f: Figure) => f.zero ?? f.value === 0
  return (
    <div
      className={className ? `figure-strip ${className}` : 'figure-strip'}
      data-flush={flush || undefined}
      data-press={figures.some((f) => f.to !== undefined || f.onPress) || undefined}
      data-share={figures.some((f) => f.share) || undefined}
      style={{ '--figures': figures.length } as CSSProperties}
    >
      {figures.map((f) => {
        const zero = isZero(f)
        const n = (
          <span
            className="figure-strip-n"
            style={f.tone && !zero ? { color: `var(--${f.tone})` } : undefined}
          >
            {typeof f.value === 'number' ? formatNumber(f.value) : f.value}
          </span>
        )
        const pressable = !loading && (f.to !== undefined || f.onPress !== undefined) && (!zero || !!f.active)
        const value = loading ? (
          <div className="figure-strip-n">
            <Skeleton h="0.8em" w="2.4em" my="0.125em" />
          </div>
        ) : f.delta !== undefined && Math.round(f.delta * 100) !== 0 && !zero ? (
          // "-100%" beside a 0 would repeat the 0 as an alarm, and "0%" beside "5/30" reads as a share.
          <div className="figure-strip-value">
            {n}
            <span
              className="figure-strip-delta"
              data-tone={f.delta > 0 ? 'up' : 'down'}
              title={deltaLabel}
            >
              {formatSignedPercent(f.delta)}
            </span>
          </div>
        ) : (
          n
        )
        const mark = f.mark && <span className="figure-strip-mark">{f.mark}</span>
        // While loading, a hint keeps its line so the cell is already its loaded height.
        const hint = f.hint && <span className="figure-strip-hint">{loading ? '\u00a0' : f.hint}</span>
        const share = f.share && <ShareBar {...f.share} loading={loading} />
        const top = f.status && (
          <span className="figure-strip-status">
            <span className="figure-strip-l">
              <f.status.icon size={16} aria-hidden />
              {f.label}
            </span>
            {!loading && <SignalStatus {...f.status.signal} />}
          </span>
        )
        if (pressable) {
          return (
            <PressableCell key={f.label} figure={f} zero={zero}>
              {mark}
              {top}
              <span className="figure-strip-head">
                {value}
                <PressCue action={f.action} active={f.active} key={f.active ? 'on' : 'off'} />
              </span>
              {top ? null : f.tip ? (
                <span className="column-hint figure-strip-l">
                  {f.label}
                  <IconInfoCircle className="column-hint-icon" size={13} aria-hidden="true" />
                </span>
              ) : (
                <span className="figure-strip-l">{f.label}</span>
              )}
              {hint}
              {share}
              {f.action && <VisuallyHidden>, {f.action}</VisuallyHidden>}
            </PressableCell>
          )
        }
        return (
          <div
            className="figure-strip-item"
            key={f.label}
            data-zero={(!loading && zero) || undefined}
            data-mark={f.mark ? true : undefined}
          >
            {mark}
            {top}
            {value}
            {top ? null : f.tip ? (
              <HintLabel tip={f.tip} className="figure-strip-l">
                {f.label}
              </HintLabel>
            ) : (
              <span className="figure-strip-l">{f.label}</span>
            )}
            {hint}
            {share}
          </div>
        )
      })}
    </div>
  )
}

/**
 * The cell as one link or button, named by its number, label and verb. Its tip opens from the whole
 * cell, because the label cannot be a focus stop of its own in here.
 */
function PressableCell({ figure: f, zero, children }: { figure: Figure; zero: boolean; children: ReactNode }) {
  const tipId = useId()
  const cell = {
    className: 'figure-strip-item',
    'data-press': true,
    'data-active': f.active || undefined,
    'data-zero': zero || undefined,
    'data-mark': f.mark ? true : undefined,
    'aria-describedby': f.tip ? tipId : undefined,
  }
  const content = (
    <>
      {children}
      {f.tip && (
        <span id={tipId} hidden>
          {f.tip}
        </span>
      )}
    </>
  )
  return (
    <Tooltip label={f.tip} describedAtRest>
      {f.to !== undefined ? (
        <Link to={f.to} aria-current={f.active || undefined} {...cell}>
          {content}
        </Link>
      ) : (
        <button type="button" onClick={f.onPress} aria-pressed={f.active} {...cell}>
          {content}
        </button>
      )}
    </Tooltip>
  )
}

/** The verb and arrow in the number's line, or "Showing" and a cross. Too narrow for both, only the icon stays. */
function PressCue({ action, active }: { action?: string; active?: boolean }) {
  const { t } = useLingui()
  const text = active ? t`Showing` : action
  // Hidden: the cell's name already ends in the verb, and its pressed state says the rest.
  return (
    <span className="figure-strip-cue" aria-hidden="true">
      {active ? <IconX size={13} /> : <IconArrowRight size={13} />}
      {text && <span>{text}</span>}
    </span>
  )
}

/** How much of the whole a figure is. */
function ShareBar({ value, total: whole, loading }: { value: number; total: number; loading?: boolean }) {
  const { t } = useLingui()
  const have = formatNumber(value)
  const total = formatNumber(whole)
  return (
    <span className="figure-strip-share">
      <ProgressBar kind="share" value={loading ? 0 : value} max={whole} />
      {!loading && whole > 0 && <VisuallyHidden>, {t`${have} of ${total}`}</VisuallyHidden>}
    </span>
  )
}

const HINT_EVENTS = { hover: true, focus: true, touch: true }

/**
 * A label with a plain-words tooltip, marked by an info glyph. It takes focus so the tooltip opens
 * from the keyboard, and screen readers get the tip as its description.
 */
export function HintLabel({
  tip,
  children,
  className,
  maw = 260,
}: {
  tip: string
  children: ReactNode
  className?: string
  maw?: number
}) {
  const id = useId()
  return (
    <>
      <Tooltip label={tip} maw={maw} events={HINT_EVENTS}>
        <span className={className ? `column-hint ${className}` : 'column-hint'} tabIndex={0} aria-describedby={id}>
          {children}
          <IconInfoCircle className="column-hint-icon" size={13} aria-hidden="true" />
        </span>
      </Tooltip>
      <VisuallyHidden id={id}>{tip}</VisuallyHidden>
    </>
  )
}

/**
 * Shows or hides a strip with a height and opacity transition. The first render takes `shown` as is,
 * so mount it once the data has loaded, or pass `still` until it has. Under reduced motion the height
 * cannot move, so a hiding strip fades first and only then gives up its row.
 */
export function FigureStripReveal({
  shown,
  still = false,
  children,
}: {
  shown: boolean
  /** Takes or gives up its room at once: the page around it is only now arriving. */
  still?: boolean
  children: ReactNode
}) {
  const [collapsed, setCollapsed] = useState(!shown)
  if (shown && collapsed) setCollapsed(false)
  // Without a transition there is no end to wait for.
  if (!shown && !collapsed && still) setCollapsed(true)
  return (
    <div
      className="figure-strip-reveal"
      data-hidden={!shown || undefined}
      data-still={still || undefined}
      data-collapsed={collapsed || undefined}
      inert={!shown}
      onTransitionEnd={(e) => {
        if (e.target === e.currentTarget && e.propertyName === 'opacity' && !shown) setCollapsed(true)
      }}
    >
      <div>{children}</div>
    </div>
  )
}
