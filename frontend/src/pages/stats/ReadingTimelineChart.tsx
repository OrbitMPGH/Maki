import { useState } from 'react'

interface Datum {
  bucket: string
  Chapters?: number
  Hours?: number
}

function niceCeil(maxVal: number): number {
  if (maxVal <= 0) return 4
  const exp = Math.floor(Math.log10(maxVal))
  const base = 10 ** exp
  const frac = maxVal / base
  const nice = frac <= 1 ? 1 : frac <= 2 ? 2 : frac <= 5 ? 5 : 10
  return nice * base
}

/**
 * Lightweight SVG bar chart for the Reading timeline so opening Stats never parses or mounts
 * Recharts above the fold. Matches `.stats-chart` and `.mantine-ChartTooltip-tooltip` styling.
 */
export default function ReadingTimelineChart({
  data,
  bucketCount,
  metric,
  unit,
  label,
}: {
  data: Datum[]
  bucketCount: number
  metric: 'chapters' | 'time'
  unit?: string
  label: string
}) {
  const [hovered, setHovered] = useState<number | null>(null)
  const key = metric === 'chapters' ? 'Chapters' : 'Hours'
  const values = data.map((d) => Number(d[key] ?? 0))
  const rawMax = values.length > 0 ? Math.max(...values) : 0
  const maxY = niceCeil(rawMax)
  const ticks = [0, maxY * 0.25, maxY * 0.5, maxY * 0.75, maxY]

  const width = 640
  const height = 240
  const padLeft = 48
  const padRight = 12
  const padTop = 10
  const padBottom = 26
  const plotW = width - padLeft - padRight
  const plotH = height - padTop - padBottom
  const count = Math.max(data.length, 1)
  const slotW = plotW / count
  const barW = Math.max(2, Math.min(28, slotW * 0.72))
  const xStep = Math.max(1, Math.ceil(bucketCount / 8))

  const active = hovered !== null ? data[hovered] : undefined
  const activeVal = hovered !== null ? values[hovered] : 0

  return (
    <div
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
        preserveAspectRatio="none"
        style={{ width: '100%', height: '100%', display: 'block', overflow: 'visible' }}
        role="img"
        aria-label={label}
      >
        {ticks.map((t, i) => {
          const y = padTop + plotH - (t / maxY) * plotH
          const text = Number.isInteger(t) ? String(t) : t.toFixed(1)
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
                fontSize={11}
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
          return (
            <g key={d.bucket} onMouseEnter={() => setHovered(i)}>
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
                  fontSize={11}
                  className="tnum"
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
          <div style={{ color: 'var(--ink-2)' }} className="tnum">
            {label}: {activeVal}
            {unit ?? ''}
          </div>
        </div>
      )}
    </div>
  )
}
