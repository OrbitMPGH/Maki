import { useId, useState, type CSSProperties, type ReactNode } from 'react'
import { Skeleton, VisuallyHidden } from '@mantine/core'
import { formatNumber, formatSignedPercent } from '../../format'
import { IconInfoCircle } from '../../lib/icons'
import { Tooltip } from './Tooltip'

export interface Figure {
  label: string; value: number | ReactNode; tone?: 'ok' | 'warn' | 'danger' | 'info'; zero?: boolean; delta?: number; hint?: ReactNode;
  tip?: string; mark?: ReactNode;
}

export function FigureStrip({ figures, flush, loading, deltaLabel, className }:  { figures: Figure[]; flush?: boolean; loading?: boolean; deltaLabel?: string; className?: string }) {
  const isZero = (f: Figure) => f.zero ?? f.value === 0
  return (
    <div className={className ? `figure-strip ${className}` : 'figure-strip'} data-flush={flush || undefined} style={{ '--figures': figures.length } as CSSProperties}>
      {figures.map((f) => {
        const zero = isZero(f)
        const n = (
          <span className="figure-strip-n tnum" style={f.tone && !zero ? { color: `var(--${f.tone})` } : undefined}>
            {typeof f.value === 'number' ? formatNumber(f.value) : f.value}
          </span>
        )
        return (
          <div className="figure-strip-item" key={f.label} data-zero={(!loading && zero) || undefined} data-mark={f.mark ? true : undefined}>
            {f.mark && <span className="figure-strip-mark">{f.mark}</span>}
            {loading ? (<div className="figure-strip-n"> <Skeleton h="0.8em" w="2.4em" my="0.125em" /> </div>) : f.delta !== undefined && Math.round(f.delta * 100) !== 0 && !zero ? (
              <div className="figure-strip-value">
                {n}
                <span className="figure-strip-delta tnum" data-tone={f.delta > 0 ? 'up' : 'down'} title={deltaLabel}>{formatSignedPercent(f.delta)}</span>
              </div>
            ) : (n)}
            {f.tip ? (<HintLabel tip={f.tip} className="figure-strip-l"> {f.label} </HintLabel>) : (<span className="figure-strip-l">{f.label}</span>)}
            {f.hint && <span className="figure-strip-hint">{loading ? '\u00a0' : f.hint}</span>}
          </div>
        )
      })}
    </div>
  )
}
const HINT_EVENTS = { hover: true, focus: true, touch: true }

export function HintLabel({ tip, children, className, maw = 260 }:  { tip: string; children: ReactNode; className?: string; maw?: number }) {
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

export function FigureStripReveal({ shown, children }: { shown: boolean; children: ReactNode }) {
  const [collapsed, setCollapsed] = useState(!shown)
  if (shown && collapsed) setCollapsed(false)
  return (
    <div
      className="figure-strip-reveal" data-hidden={!shown || undefined} data-collapsed={collapsed || undefined} inert={!shown}
      onTransitionEnd={(e) => { if (e.target === e.currentTarget && e.propertyName === 'opacity' && !shown) setCollapsed(true) }}
    >
      <div>{children}</div>
    </div>
  )
}
