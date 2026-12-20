import { useEffect, useRef, useState } from 'react'
import { flushSync } from 'react-dom'
import type { KeyboardEvent, PointerEvent } from 'react'

export type ColumnSpec = { width: number; min: number; max?: number }
const KEY_STEP = 16
const DEFAULT_MAX = 640

function clampWidth(spec: ColumnSpec, width: number) { return Math.round(Math.min(spec.max ?? DEFAULT_MAX, Math.max(spec.min, width))) }

function readWidths<K extends string>(storageKey: string, specs: Record<K, ColumnSpec>): Record<K, number> {
  const widths = {} as Record<K, number>
  let stored: Partial<Record<K, unknown>> = {}
  try {
    const parsed: unknown = JSON.parse(localStorage.getItem(storageKey) ?? '{}')
    if (parsed && typeof parsed === 'object') stored = parsed as Partial<Record<K, unknown>>
  } catch {
  }
  for (const key of Object.keys(specs) as K[]) {
    const value = stored[key]
    widths[key] = typeof value === 'number' && Number.isFinite(value) ? clampWidth(specs[key], value) : specs[key].width
  }
  return widths
}
export type LiveResize<K extends string> = (widths: Record<K, number>, key: K, shift: number) => void
export type PrepareResize<K extends string> = (widths: Record<K, number>) => Record<K, number>

export function useColumnWidths<K extends string>(
  storageKey: string,
  specs: Record<K, ColumnSpec>,
  onLive?: LiveResize<K>,
  onPrepare?: PrepareResize<K>,
) {
  const [widths, setWidths] = useState(() => readWidths(storageKey, specs))
  const latest = useRef(widths)
  latest.current = widths
  const live = useRef(onLive)
  live.current = onLive
  const prepare = useRef(onPrepare)
  prepare.current = onPrepare
  const abortDrag = useRef<(() => void) | null>(null)
  useEffect(() => () => abortDrag.current?.(), [])
  const prepared = () => prepare.current?.({ ...latest.current }) ?? { ...latest.current }
  const persist = (next: Record<K, number>) => {
    const changed: Partial<Record<K, number>> = {}
    for (const key of Object.keys(specs) as K[]) { if (next[key] !== specs[key].width) changed[key] = next[key] }
    try {
      if (Object.keys(changed).length === 0) localStorage.removeItem(storageKey)
      else localStorage.setItem(storageKey, JSON.stringify(changed))
    } catch {
    }
  }
  const commit = (next: Record<K, number>) => { latest.current = next; setWidths(next); persist(next) }
  const setWidth = (key: K, width: number) => commit({ ...prepared(), [key]: clampWidth(specs[key], width) })
  const renderedWidth = (key: K, handle: HTMLElement) => handle.parentElement?.getBoundingClientRect().width ?? latest.current[key]
  const handleProps = (key: K, edge: 'start' | 'end' = 'end') => {
    const sign = edge === 'start' ? -1 : 1
    return {
      role: 'separator' as const,
      'aria-orientation': 'vertical' as const,
      'aria-valuenow': widths[key],
      'aria-valuemin': specs[key].min,
      'aria-valuemax': specs[key].max ?? DEFAULT_MAX,
      tabIndex: 0,
      className: 'column-resize-handle',
      'data-edge': edge,
      onClick: (e: { stopPropagation: () => void }) => e.stopPropagation(),
      onDoubleClick: () => commit({ ...latest.current, [key]: specs[key].width }),
      onKeyDown: (e: KeyboardEvent<HTMLElement>) => {
        if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return
        e.preventDefault()
        const step = (e.key === 'ArrowRight' ? KEY_STEP : -KEY_STEP) * sign
        setWidth(key, renderedWidth(key, e.currentTarget) + step)
      },
      onPointerDown: (e: PointerEvent<HTMLElement>) => {
        if (e.button !== 0) return
        e.preventDefault()
        const handle = e.currentTarget
        const cell = handle.parentElement
        if (!cell) return
        abortDrag.current?.()
        const startX = e.clientX
        const startWidth = renderedWidth(key, handle)
        let current = prepared()
        let pendingX: number | null = null
        let frame = 0
        let moved = false
        const apply = () => {
          frame = 0
          if (pendingX === null) return
          moved = true
          const width = clampWidth(specs[key], startWidth + (pendingX - startX) * sign)
          pendingX = null
          current = { ...current, [key]: width }
          cell.style.width = `${width}px`
          live.current?.(current, key, cell.getBoundingClientRect().width - startWidth)
        }
        const onMove = (ev: globalThis.PointerEvent) => {
          pendingX = ev.clientX
          if (!frame) frame = requestAnimationFrame(apply)
        }
        const cleanup = () => {
          handle.removeEventListener('pointermove', onMove)
          handle.removeEventListener('pointerup', onEnd)
          handle.removeEventListener('pointercancel', onEnd)
          if (frame) { cancelAnimationFrame(frame); frame = 0 }
          document.body.classList.remove('column-resizing')
          delete handle.dataset.resizing
          if (abortDrag.current === cleanup) abortDrag.current = null
        }
        const onEnd = () => {
          cleanup()
          apply()
          if (!moved) return
          latest.current = current
          flushSync(() => setWidths(current))
          persist(current)
          live.current?.(current, key, 0)
        }
        abortDrag.current = cleanup
        handle.setPointerCapture(e.pointerId)
        document.body.classList.add('column-resizing')
        handle.dataset.resizing = 'true'
        handle.addEventListener('pointermove', onMove)
        handle.addEventListener('pointerup', onEnd)
        handle.addEventListener('pointercancel', onEnd)
      },
    }
  }
  return { widths, handleProps }
}
