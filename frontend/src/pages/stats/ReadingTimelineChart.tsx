import { useEffect, useRef, useState, type CSSProperties, type KeyboardEvent, type ReactNode } from 'react'
import { Button } from '@mantine/core'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { axisTicks, labelEvery } from './chartAxis'

interface Datum {
  /** What `onPress` and `tip` are called with. The label when left out. */
  key?: string
  bucket: string
  Chapters?: number
  Hours?: number
}

/** The tip's largest width, as in stats-diary.css, and its distance from the bar. */
const TIP_WIDTH = 264
const TIP_GAP = 8

/**
 * Lightweight SVG bar chart for the Reading timeline so opening Stats never parses or mounts
 * Recharts above the fold. Matches `.stats-chart` and `.mantine-ChartTooltip-tooltip` styling.
 * With `onPress` a bar's whole column is a button. `tip` fills the tooltip in place of the label and figure.
 * Under a finger there is no pointing: the first tap shows the tip under the chart, with a button that presses.
 * The bars are one Tab stop with arrow keys between them.
 */
export default function ReadingTimelineChart({
  data,
  bucketCount,
  metric,
  unit,
  label,
  onPress,
  pressLabel,
  onReach,
  tip,
}: {
  data: Datum[]
  bucketCount: number
  metric: 'chapters' | 'time'
  unit?: string
  label: string
  onPress?: (bucket: string) => void
  /** The button under the chart, for a finger. */
  pressLabel?: string
  /** The bars were pointed at, tapped or focused. */
  onReach?: () => void
  tip?: (bucket: string) => ReactNode
}) {
  // By key, so a change of window doesn't leave the tip on whatever bar took the place.
  const [hoveredKey, setHovered] = useState<string | null>(null)
  const [tappedKey, setTapped] = useState<string | null>(null)
  const [stopKey, setStop] = useState<string | null>(null)
  const touch = useRef(false)
  const refocus = useRef(false)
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
  // A few minutes don't fill an axis of whole minutes.
  const ticks = axisTicks(metric === 'time' && rawMax > 0 ? Math.max(rawMax, 0.1) : rawMax, metric === 'chapters')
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

  const keyOf = (d: Datum) => d.key ?? d.bucket
  const indexOf = (key: string | null) => (key === null ? -1 : data.findIndex((d) => keyOf(d) === key))
  const hovered = indexOf(hoveredKey)
  const active = hovered >= 0 ? data[hovered] : undefined
  const tapped = data[indexOf(tappedKey)]
  // The newest bar with something on it, until an arrow key moves it.
  const stop = indexOf(stopKey) >= 0 ? indexOf(stopKey) : Math.max(0, values.findLastIndex((v) => v > 0))

  const focusBar = (index: number) =>
    wrapRef.current?.querySelectorAll<SVGGElement>('.timeline-bar')[index]?.focus({ preventScroll: true })
  const firstKey = data[0] && keyOf(data[0])
  // Pressing a month replaces the bars, and the one that had the focus with them: at once for the new
  // window, and again when its days are in. Leaving the bars ends it (onBlur).
  useEffect(() => {
    if (refocus.current) focusBar(stop)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [firstKey])

  // The tapped bar's tip comes into view, again when its covers make it taller.
  const tappedRef = useRef<HTMLDivElement>(null)
  const tappedHeight = useRef(0)
  useEffect(() => {
    const el = tappedRef.current
    const taller = el !== null && el.offsetHeight > tappedHeight.current
    tappedHeight.current = el?.offsetHeight ?? 0
    if (taller) el.scrollIntoView({ block: 'nearest', behavior: scrollBehavior() })
  })

  const press = (index: number, keyboard: boolean) => {
    refocus.current = keyboard
    setHovered(null)
    onPress?.(keyOf(data[index]))
  }
  // Time runs left to right here in every language, so the arrows do too.
  const onBarKeyDown = (index: number, e: KeyboardEvent) => {
    if (e.key === 'Escape' && active) {
      e.stopPropagation()
      setHovered(null)
      return
    }
    if (onPress && (e.key === 'Enter' || e.key === ' ')) {
      e.preventDefault()
      press(index, true)
      return
    }
    const to =
      e.key === 'ArrowRight'
        ? index + 1
        : e.key === 'ArrowLeft'
          ? index - 1
          : e.key === 'Home'
            ? 0
            : e.key === 'End'
              ? data.length - 1
              : undefined
    if (to === undefined) return
    e.preventDefault()
    if (!data[to]) return
    setStop(keyOf(data[to]))
    focusBar(to)
  }

  // Beside its bar, toward the middle, and never past the chart's edge.
  const tipPlace = (): CSSProperties => {
    const from = padLeft + hovered * slotW
    const room = Math.max(0, width - TIP_WIDTH)
    return from + slotW / 2 > width / 2
      ? { right: Math.min(room, width - from + TIP_GAP) }
      : { left: Math.min(room, from + slotW + TIP_GAP) }
  }

  return (
    <>
      <div
        ref={wrapRef}
        className="stats-chart"
        style={{
          position: 'relative',
          height,
          width: '100%',
          userSelect: 'none',
        }}
        onPointerDown={(e) => {
          touch.current = e.pointerType === 'touch'
        }}
        onKeyDown={() => {
          touch.current = false
        }}
        onPointerLeave={() => setHovered(null)}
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
            const h = v > 0 ? Math.max(2, (v / maxY) * plotH) : 0
            const cx = padLeft + (i + 0.5) * slotW
            const x = cx - barW / 2
            const y = padTop + plotH - h
            const key = keyOf(d)
            const isHover = hovered === i || (tapped !== undefined && d === tapped)
            const showLabel = i % xStep === 0
            return (
              <g
                key={key}
                className="timeline-bar"
                tabIndex={i === stop ? 0 : -1}
                aria-label={`${d.bucket}: ${v}${unit ?? ''}`}
                onPointerEnter={(e) => {
                  if (e.pointerType === 'touch') return
                  setHovered(key)
                  onReach?.()
                }}
                onFocus={() => {
                  setStop(key)
                  onReach?.()
                  if (!touch.current) setHovered(key)
                }}
                onBlur={() => {
                  refocus.current = false
                  setHovered((cur) => (cur === key ? null : cur))
                }}
                role={onPress && 'button'}
                onClick={() => {
                  if (!touch.current) {
                    if (onPress) press(i, false)
                    return
                  }
                  touch.current = false
                  onReach?.()
                  setHovered(null)
                  setTapped((cur) => (cur === key ? null : key))
                }}
                onKeyDown={(e) => onBarKeyDown(i, e)}
                style={{ outline: 'none', cursor: onPress && 'pointer' }}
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

        {active && (
          <div className="mantine-ChartTooltip-tooltip timeline-tip mv-fade" style={tipPlace()}>
            {tip?.(keyOf(active)) ?? (
              <>
                <div className="mantine-ChartTooltip-tooltipLabel">{active.bucket}</div>
                <div>
                  {label}: {values[hovered]}
                  {unit ?? ''}
                </div>
              </>
            )}
          </div>
        )}
      </div>
      {tapped && (
        <div ref={tappedRef} className="timeline-tapped mv-rise" aria-live="polite">
          {tip?.(keyOf(tapped)) ?? `${tapped.bucket}: ${values[data.indexOf(tapped)]}${unit ?? ''}`}
          {/* A day can have time on it and no finished chapter, whichever of the two is shown. */}
          {onPress && ((tapped.Chapters ?? 0) > 0 || (tapped.Hours ?? 0) > 0) && (
            <Button variant="default" fullWidth onClick={() => press(data.indexOf(tapped), false)}>
              {pressLabel}
            </Button>
          )}
        </div>
      )}
    </>
  )
}
