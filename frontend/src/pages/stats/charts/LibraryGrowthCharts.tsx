import { useEffect, useId, useRef, useState, type KeyboardEvent } from 'react'
import { Text } from '@mantine/core'
import { formatBytes, formatNumber } from '../../../format'
import { axisTicks, labelEvery } from '../chartAxis'
import { statsSeriesColor } from '../chartTheme'

export interface GrowthDatum {
  bucket: string
  added: number
  total: number
}

export interface LibraryGrowthChartsProps {
  data: GrowthDatum[]
  metric: 'series' | 'size'
  totalLabel: string
  addedLabel: string
}

const PAD_LEFT = 64
const PAD_RIGHT = 12
const TOTAL_HEIGHT = 170
const TOTAL_PAD_TOP = 10
const TOTAL_PAD_BOTTOM = 10
const ADDED_HEIGHT = 110
const ADDED_PAD_TOP = 8
const ADDED_PAD_BOTTOM = 24
const CURSOR_FILL = 'color-mix(in srgb, var(--ink) 6%, transparent)'

/**
 * Clean Y-axis ticks for byte counts on 1024-based unit boundaries, so disk-size charts land on
 * round labels (for example 0 B, 4 GB, 8 GB) instead of 4.7 GB / 9.3 GB.
 */
export function bytesAxisTicks(max: number): number[] {
  if (max <= 0) return [0]
  const exponent = Math.min(4, Math.max(0, Math.floor(Math.log(max) / Math.log(1024))))
  const unit = 1024 ** exponent
  if (exponent === 0) return axisTicks(max, true)
  const scaled = max / unit
  if (scaled < 4) {
    const subUnit = 1024 ** (exponent - 1)
    const step = scaled <= 1 + 1e-9 ? 256 * subUnit : scaled <= 2.5 + 1e-9 ? 512 * subUnit : unit
    const count = Math.ceil(max / step - 1e-9)
    return Array.from({ length: count + 1 }, (_, i) => i * step)
  }
  return axisTicks(scaled, true).map((tick) => tick * unit)
}

/**
 * Fritsch-Carlson monotone cubic spline path through points ordered by increasing x. Keeps curves
 * smooth without overshooting below zero or past local peaks.
 */
export function monotonePath(points: ReadonlyArray<{ x: number; y: number }>): string {
  const n = points.length
  if (n === 0) return ''
  if (n === 1) return `M ${points[0].x} ${points[0].y}`
  if (n === 2) return `M ${points[0].x} ${points[0].y} L ${points[1].x} ${points[1].y}`

  const dx: number[] = new Array(n - 1)
  const slopes: number[] = new Array(n - 1)
  for (let i = 0; i < n - 1; i++) {
    dx[i] = points[i + 1].x - points[i].x
    slopes[i] = dx[i] !== 0 ? (points[i + 1].y - points[i].y) / dx[i] : 0
  }

  const m: number[] = new Array(n)
  m[0] = slopes[0]
  m[n - 1] = slopes[n - 2]
  for (let i = 1; i < n - 1; i++) {
    if (slopes[i - 1] * slopes[i] <= 0) {
      m[i] = 0
    } else {
      m[i] = (slopes[i - 1] + slopes[i]) / 2
    }
  }

  for (let i = 0; i < n - 1; i++) {
    const d = slopes[i]
    if (d === 0) {
      m[i] = 0
      m[i + 1] = 0
      continue
    }
    const alpha = m[i] / d
    const beta = m[i + 1] / d
    const mag = alpha * alpha + beta * beta
    if (mag > 9) {
      const scale = 3 / Math.sqrt(mag)
      m[i] = scale * alpha * d
      m[i + 1] = scale * beta * d
    }
  }

  let path = `M ${points[0].x} ${points[0].y}`
  for (let i = 0; i < n - 1; i++) {
    const h = dx[i]
    const cp1x = points[i].x + h / 3
    const cp1y = points[i].y + (m[i] * h) / 3
    const cp2x = points[i + 1].x - h / 3
    const cp2y = points[i + 1].y - (m[i + 1] * h) / 3
    path += ` C ${cp1x} ${cp1y}, ${cp2x} ${cp2y}, ${points[i + 1].x} ${points[i + 1].y}`
  }
  return path
}

/**
 * Paired inline-SVG Total (area) and Added (bar) charts for Library growth. Both share one
 * ResizeObserver and band axis so every step in Total aligns over the bar that produced it, and
 * hover/focus tooltips go through the app's delegated TipLayer via `data-tip`.
 */
export function LibraryGrowthCharts({
  data,
  metric,
  totalLabel,
  addedLabel,
}: LibraryGrowthChartsProps) {
  const wrapRef = useRef<HTMLDivElement>(null)
  const totalSvgRef = useRef<SVGSVGElement>(null)
  const addedSvgRef = useRef<SVGSVGElement>(null)
  const gradId = useId()
  const [width, setWidth] = useState(560)
  const [hovered, setHovered] = useState<number | null>(null)
  const [stopIndex, setStopIndex] = useState(() => Math.max(0, data.length - 1))

  const hasData = data.length > 0

  useEffect(() => {
    if (!hasData) return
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
  }, [hasData])

  if (!hasData) return null

  const formatValue = metric === 'size' ? formatBytes : formatNumber
  const count = data.length
  const safeStop = Math.min(stopIndex, count - 1)
  const plotW = Math.max(120, width - PAD_LEFT - PAD_RIGHT)
  const slotW = plotW / count
  const barW = Math.max(2, Math.min(28, slotW * 0.72))
  const xStep = labelEvery(count, width)

  const totalValues = data.map((d) => d.total)
  const addedValues = data.map((d) => d.added)
  const maxTotalRaw = Math.max(0, ...totalValues)
  const maxAddedRaw = Math.max(0, ...addedValues)
  const totalTicks = metric === 'size' ? bytesAxisTicks(maxTotalRaw) : axisTicks(maxTotalRaw, true)
  const addedTicks = metric === 'size' ? bytesAxisTicks(maxAddedRaw) : axisTicks(maxAddedRaw, true)
  const maxTotal = Math.max(totalTicks[totalTicks.length - 1] ?? 0, 1)
  const maxAdded = Math.max(addedTicks[addedTicks.length - 1] ?? 0, 1)

  const totalPlotH = TOTAL_HEIGHT - TOTAL_PAD_TOP - TOTAL_PAD_BOTTOM
  const totalBaseline = TOTAL_PAD_TOP + totalPlotH
  const totalPoints = data.map((d, i) => ({
    x: PAD_LEFT + (i + 0.5) * slotW,
    y: totalBaseline - (d.total / maxTotal) * totalPlotH,
  }))

  const linePath =
    totalPoints.length === 1
      ? `M ${Math.max(PAD_LEFT, totalPoints[0].x - barW / 2)} ${totalPoints[0].y} L ${Math.min(width - PAD_RIGHT, totalPoints[0].x + barW / 2)} ${totalPoints[0].y}`
      : monotonePath(totalPoints)

  const areaStartX =
    totalPoints.length === 1 ? Math.max(PAD_LEFT, totalPoints[0].x - barW / 2) : totalPoints[0].x
  const areaEndX =
    totalPoints.length === 1
      ? Math.min(width - PAD_RIGHT, totalPoints[0].x + barW / 2)
      : totalPoints[totalPoints.length - 1].x
  const areaPath = `${linePath} L ${areaEndX} ${totalBaseline} L ${areaStartX} ${totalBaseline} Z`

  const addedPlotH = ADDED_HEIGHT - ADDED_PAD_TOP - ADDED_PAD_BOTTOM
  const addedBaseline = ADDED_PAD_TOP + addedPlotH

  const handleKeyDown = (svg: SVGSVGElement | null, index: number, e: KeyboardEvent) => {
    const next =
      e.key === 'ArrowRight'
        ? index + 1
        : e.key === 'ArrowLeft'
          ? index - 1
          : e.key === 'Home'
            ? 0
            : e.key === 'End'
              ? count - 1
              : undefined
    if (next === undefined) return
    e.preventDefault()
    if (next < 0 || next >= count) return
    setStopIndex(next)
    setHovered(next)
    svg?.querySelectorAll<SVGGElement>('[data-growth-col]')[next]?.focus({ preventScroll: true })
  }

  const color = statsSeriesColor.you

  return (
    <div
      ref={wrapRef}
      className="stats-chart"
      style={{ width: '100%', userSelect: 'none' }}
      onPointerLeave={() => setHovered(null)}
    >
      <Text size="xs" fw={600} c="var(--ink-3)" mb={4}>
        {totalLabel}
      </Text>
      <svg
        ref={totalSvgRef}
        viewBox={`0 0 ${width} ${TOTAL_HEIGHT}`}
        style={{ width: '100%', height: TOTAL_HEIGHT, display: 'block', overflow: 'visible' }}
        role="group"
        aria-label={totalLabel}
      >
        <defs>
          <linearGradient id={gradId} x1="0" y1="0" x2="0" y2="1">
            <stop offset="0%" stopColor={color} stopOpacity={0.28} />
            <stop offset="100%" stopColor={color} stopOpacity={0.02} />
          </linearGradient>
        </defs>

        {totalTicks.map((tick, i) => {
          const y = totalBaseline - (tick / maxTotal) * totalPlotH
          return (
            <g key={i}>
              <line
                x1={PAD_LEFT}
                x2={width - PAD_RIGHT}
                y1={y}
                y2={y}
                stroke="var(--border)"
                strokeWidth={1}
                strokeDasharray={i === 0 ? undefined : '2 2'}
              />
              <text
                x={PAD_LEFT - 8}
                y={y + 4}
                textAnchor="end"
                fill="var(--ink-3)"
                style={{ fontSize: 'var(--type-micro)' }}
                className="tnum"
              >
                {formatValue(tick)}
              </text>
            </g>
          )
        })}

        <path d={areaPath} fill={`url(#${gradId})`} />
        <path
          d={linePath}
          fill="none"
          stroke={color}
          strokeWidth={2}
          strokeLinecap="round"
          strokeLinejoin="round"
        />

        {totalPoints.length === 1 && (
          <circle
            cx={totalPoints[0].x}
            cy={totalPoints[0].y}
            r={3.5}
            fill={color}
            stroke="var(--surface)"
            strokeWidth={1.5}
          />
        )}

        {data.map((d, i) => {
          const pt = totalPoints[i]
          const active = hovered === i
          const formatted = formatValue(d.total)
          const tip = `${d.bucket} · ${totalLabel}: ${formatted}`
          return (
            <g
              key={d.bucket}
              role="img"
              data-growth-col=""
              tabIndex={i === safeStop ? 0 : -1}
              data-tip={tip}
              aria-label={tip}
              onPointerEnter={() => setHovered(i)}
              onFocus={() => {
                setStopIndex(i)
                setHovered(i)
              }}
              onBlur={() => setHovered((cur) => (cur === i ? null : cur))}
              onKeyDown={(e) => handleKeyDown(totalSvgRef.current, i, e)}
            >
              <rect
                x={PAD_LEFT + i * slotW}
                y={TOTAL_PAD_TOP}
                width={slotW}
                height={totalPlotH}
                fill={active ? CURSOR_FILL : 'transparent'}
              />
              {active && (
                <circle
                  cx={pt.x}
                  cy={pt.y}
                  r={3.5}
                  fill={color}
                  stroke="var(--surface)"
                  strokeWidth={1.5}
                />
              )}
            </g>
          )
        })}
      </svg>

      <Text size="xs" fw={600} c="var(--ink-3)" mt="xs" mb={4}>
        {addedLabel}
      </Text>
      <svg
        ref={addedSvgRef}
        viewBox={`0 0 ${width} ${ADDED_HEIGHT}`}
        style={{ width: '100%', height: ADDED_HEIGHT, display: 'block', overflow: 'visible' }}
        role="group"
        aria-label={addedLabel}
      >
        {addedTicks.map((tick, i) => {
          const y = addedBaseline - (tick / maxAdded) * addedPlotH
          return (
            <g key={i}>
              <line
                x1={PAD_LEFT}
                x2={width - PAD_RIGHT}
                y1={y}
                y2={y}
                stroke="var(--border)"
                strokeWidth={1}
                strokeDasharray={i === 0 ? undefined : '2 2'}
              />
              <text
                x={PAD_LEFT - 8}
                y={y + 4}
                textAnchor="end"
                fill="var(--ink-3)"
                style={{ fontSize: 'var(--type-micro)' }}
                className="tnum"
              >
                {formatValue(tick)}
              </text>
            </g>
          )
        })}

        {data.map((d, i) => {
          const h = d.added > 0 && maxAdded > 0 ? Math.max(2, (d.added / maxAdded) * addedPlotH) : 0
          const cx = PAD_LEFT + (i + 0.5) * slotW
          const x = cx - barW / 2
          const y = addedBaseline - h
          const active = hovered === i
          const showLabel = i % xStep === 0
          const formatted = formatValue(d.added)
          const tip = `${d.bucket} · ${addedLabel}: ${formatted}`
          return (
            <g
              key={d.bucket}
              role="img"
              data-growth-col=""
              tabIndex={i === safeStop ? 0 : -1}
              data-tip={tip}
              aria-label={tip}
              onPointerEnter={() => setHovered(i)}
              onFocus={() => {
                setStopIndex(i)
                setHovered(i)
              }}
              onBlur={() => setHovered((cur) => (cur === i ? null : cur))}
              onKeyDown={(e) => handleKeyDown(addedSvgRef.current, i, e)}
            >
              <rect
                x={PAD_LEFT + i * slotW}
                y={ADDED_PAD_TOP}
                width={slotW}
                height={addedPlotH}
                fill={active ? CURSOR_FILL : 'transparent'}
              />
              {h > 0 && (
                <rect
                  x={x}
                  y={y}
                  width={barW}
                  height={h}
                  rx={Math.min(3, barW / 2)}
                  fill={color}
                />
              )}
              {showLabel && (
                <text
                  x={cx}
                  y={ADDED_HEIGHT - 6}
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
    </div>
  )
}
