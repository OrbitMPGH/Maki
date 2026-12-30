import { useEffect, useRef, useState, type ReactNode } from 'react'
import { axisTicks, labelEvery } from './chartAxis'

interface Datum {
  /** What `onPress` and `tip` are called with. The label when left out. */
  key?: string
  bucket: string
  Chapters?: number
  Hours?: number
}

/**
 * Lightweight SVG bar chart for the Reading timeline so opening Stats never parses or mounts
 * Recharts above the fold. Matches `.stats-chart` and `.mantine-ChartTooltip-tooltip` styling.
 * With `onPress` a bar's whole column is a button. `tip` adds to the tooltip, under the figure.
 */
export default function ReadingTimelineChart({
  data,
  bucketCount,
  metric,
  unit,
  label,
  onPress,
  tip,
}: {
  data: Datum[]
  bucketCount: number
  metric: 'chapters' | 'time'
  unit?: string
  label: string
  onPress?: (bucket: string) => void
  tip?: (bucket: string) => ReactNode
}) {
  const [hovered, setHovered] = useState<number | null>(null)
  const wrapRef = useRef<HTMLDivElement>(null)
  const [width, setWidth] = useState(640)

  useEffect(() => {
    const el = wrapRef.current
    if (!el || typeof ResizeObserver === 'undefined') return
    const update = () => {
      const next = Math.round(el.clientWidth)
      if (next > 0) setWidth((prev) => (prev === next ? prev : next))
    }
    update()
    const ro = new ResizeObserver(update)
    ro.observe(el)
    return () => ro.disconnect()
  }, [])

  const key = metric === 'chapters' ? 'Chapters' : 'Hours'
  const values = data.map((d) => Number(d[key] ?? 0))
  const rawMax = values.length > 0 ? Math.max(...values) : 0
  const ticks = axisTicks(rawMax, metric === 'chapters')
  const maxY = ticks[ticks.length - 1]

  const height = 240
  const padLeft = 48
  const padRight = 12
  const padTop = 10
  const padBottom = 26
  const plotW = Math.max(120, width - padLeft - padRight)
  const plotH = height - padTop - padBottom
  const count = Math.max(data.length, 1)
  const slotW = plotW / count
  const barW = Math.max(2, Math.min(28, slotW * 0.72))
  const xStep = labelEvery(bucketCount, width)

  const active = hovered !== null ? data[hovered] : undefined
  const activeVal = hovered !== null ? values[hovered] : 0

  return (
    <div
      ref={wrapRef}
      className="stats-chart"
      style={{
        position: 'relative',
        height,
        width: '100%',
        userSelect: 'none',
      }}
      onMouseLeave={() => setHovered(null)}
    >
      <svg
        viewBox={`0 0 ${width} ${height}`}
        style={{ width: '100%', height: '100%', display: 'block', overflow: 'visible' }}
        role={onPress ? 'group' : 'img'}
        aria-label={label}
      >
        {ticks.map((t, i) => {
          const y = padTop + plotH - (t / maxY) * plotH
          const text = Number.isInteger(t) ? String(t) : Number(t.toFixed(2)).toString()
          return (
            <g key={i}>
              <line
                x1={padLeft}
                x2={width - padRight}
                y1={y}
                y2={y}
                stroke="var(--border)"
                strokeWidth={1}
                strokeDasharray={i === 0 ? undefined : '2 2'}
              />
              <text
                x={padLeft - 8}
                y={y + 4}
                textAnchor="end"
                fill="var(--ink-3)"
                style={{ fontSize: 'var(--type-micro)' }}
                className="tnum"
              >
                {unit ? `${text}${unit}` : text}
              </text>
            </g>
          )
        })}

        {data.map((d, i) => {
          const v = values[i]
          const h = maxY > 0 ? (v / maxY) * plotH : 0
          const cx = padLeft + (i + 0.5) * slotW
          const x = cx - barW / 2
          const y = padTop + plotH - h
          const isHover = hovered === i
          const showLabel = i % xStep === 0
          const press = onPress && (() => onPress(d.key ?? d.bucket))
          return (
            <g
              key={d.bucket}
              tabIndex={0}
              aria-label={`${d.bucket}: ${v}${unit ?? ''}`}
              onMouseEnter={() => setHovered(i)}
              onFocus={() => setHovered(i)}
              onBlur={() => setHovered((cur) => (cur === i ? null : cur))}
              role={press && 'button'}
              onClick={press}
              onKeyDown={
                press &&
                ((e) => {
                  if (e.key !== 'Enter' && e.key !== ' ') return
                  e.preventDefault()
                  press()
                })
              }
              style={{ outline: 'none', cursor: press && 'pointer' }}
            >
              <rect
                x={padLeft + i * slotW}
                y={padTop}
                width={slotW}
                height={plotH}
                fill={isHover ? 'color-mix(in srgb, var(--ink) 6%, transparent)' : 'transparent'}
              />
              {h > 0 && (
                <rect
                  x={x}
                  y={y}
                  width={barW}
                  height={h}
                  rx={Math.min(3, barW / 2)}
                  fill="var(--brand)"
                />
              )}
              {showLabel && (
                <text
                  x={cx}
                  y={height - 6}
                  textAnchor="middle"
                  fill="var(--ink-3)"
                  style={{ fontSize: 'var(--type-micro)' }}
                >
                  {d.bucket}
                </text>
              )}
            </g>
          )
        })}
      </svg>

      {active && hovered !== null && (
        <div
          className="mantine-ChartTooltip-tooltip"
          style={{
            position: 'absolute',
            top: 8,
            left: `${Math.min(78, Math.max(12, ((hovered + 0.5) / count) * 100))}%`,
            transform: 'translateX(-50%)',
            pointerEvents: 'none',
            padding: '6px 10px',
            borderRadius: 'var(--mantine-radius-sm)',
            background: 'var(--surface-raised)',
            border: '1px solid var(--border-strong)',
            boxShadow: 'var(--shadow-sm)',
            fontSize: 'var(--type-meta)',
            whiteSpace: 'nowrap',
            zIndex: 2,
          }}
        >
          <div style={{ fontWeight: 600, color: 'var(--ink-hi)' }}>{active.bucket}</div>
          <div style={{ color: 'var(--ink-2)' }}>
            {label}: {activeVal}
            {unit ?? ''}
          </div>
          {tip?.(active.key ?? active.bucket)}
        </div>
      )}
    </div>
  )
}
