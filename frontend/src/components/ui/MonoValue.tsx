import { useLayoutEffect, useRef, useState, type CSSProperties } from 'react'
import { ActionIcon } from '@mantine/core'
import { IconCheck, IconCopy } from '../../lib/icons'
import { useLingui } from '@lingui/react/macro'
import { announce } from '../../lib/announce'
import { useCopyText } from './useCopyText'
import { Tooltip } from './Tooltip'

const NUMBER_TOKEN = /(?<=^|[\s_\-[(./\\])(?:vol(?:ume)?\.?|ch(?:apter)?\.?|v|c)\s?\d/gi
const MAX_TAIL = 32
const MAX_LONG_TAIL = 48

export function splitForTruncation(value: string): [head: string, tail: string] {
  let longTail = -1
  for (const m of value.matchAll(NUMBER_TOKEN)) {
    if (m.index > 0 && value.length - m.index <= MAX_TAIL) return [value.slice(0, m.index), value.slice(m.index)]
    if (m.index > 0 && value.length - m.index <= MAX_LONG_TAIL) longTail = m.index
  }
  if (longTail > 0) return [value.slice(0, longTail), value.slice(longTail)]
  const lastSeparator = Math.max(value.lastIndexOf('/'), value.lastIndexOf('\\'))
  if (value.length > 24 && lastSeparator > 0 && lastSeparator < value.length - 1 && value.length - lastSeparator <= MAX_LONG_TAIL) {
    return [value.slice(0, lastSeparator), value.slice(lastSeparator)]
  }
  const ext = /\.[A-Za-z0-9]{1,5}$/.exec(value)?.[0] ?? ''
  const keep = ext ? ext.length + 8 : 6
  if (value.length <= Math.max(keep + 4, 16)) return [value, '']
  return [value.slice(0, -keep), value.slice(-keep)]
}

export function sharedPrefixLength(values: string[]): number {
  if (values.length < 2) return 0
  let n = Math.min(...values.map((v) => v.length))
  for (const v of values) {
    let i = 0
    while (i < n && v[i] === values[0][i]) i++
    n = i
  }
  const prefix = values[0].slice(0, n)
  const boundary = Math.max(...[' ', '_', '-', '.', '/', '\\'].map((c) => prefix.lastIndexOf(c))) + 1
  return boundary >= 8 ? boundary : 0
}

export function cutSharedPrefix(prefix: string, room: number): string {
  const words = prefix.replace(/[\s_.-]+$/, '')
  const joiner = prefix.slice(words.length)
  if (words.length + joiner.length <= room) return prefix
  let keep = 0
  for (const m of words.matchAll(/[\s_.-]+/g)) { if (m.index + 1 + joiner.length <= room) keep = m.index }
  return keep >= words.length / 2 ? `${words.slice(0, keep)}…${joiner}` : '…'
}
const clipWatchers = new WeakMap<Element, () => void>()
let clipObserver: ResizeObserver | undefined
function watchSize(el: Element, onResize: () => void) {
  if (typeof ResizeObserver === 'undefined') { onResize(); return () => {} }
  clipObserver ??= new ResizeObserver((entries) => { for (const entry of entries) clipWatchers.get(entry.target)?.() })
  clipWatchers.set(el, onResize)
  clipObserver.observe(el)
  return () => { clipObserver?.unobserve(el); clipWatchers.delete(el) }
}
const WIDE = /[\u1100-\u115F\u2E80-\u303E\u3041-\u33FF\u3400-\u4DBF\u4E00-\u9FFF\uA960-\uA97F\uAC00-\uD7A3\uF900-\uFAFF\uFE30-\uFE4F\uFF00-\uFF60\uFFE0-\uFFE6\u{1F300}-\u{1FAFF}\u{20000}-\u{3FFFD}]/u
export function textWidthCh(text: string): number {
  let ch = 0
  for (const c of text) ch += WIDE.test(c) ? 2 : 1
  return ch
}

export function MonoValue({ value, full, href, copy, focusable = true, minWidth, tailCh, splitAt, wrap, fz, c }:  {
  value: string; full?: string; href?: string; copy?: boolean; focusable?: boolean; minWidth?: CSSProperties['minWidth']; tailCh?: number;
  splitAt?: number; wrap?: boolean; fz?: CSSProperties['fontSize']; c?: CSSProperties['color'];
}) {
  const { t } = useLingui()
  const { copied, copy: copyValue } = useCopyText()
  const headRef = useRef<HTMLSpanElement>(null)
  const [clipped, setClipped] = useState(false)
  const [cut, setCut] = useState<string | null>(null)
  const whole = full ?? value
  const shared = !wrap && !!splitAt && splitAt < value.length
  const [head, tail] = wrap ? [value, ''] : shared ? [value.slice(0, splitAt), value.slice(splitAt)] : splitForTruncation(value)
  const hidesSome = whole !== value || clipped
  useLayoutEffect(() => {
    const el = headRef.current
    const box = el?.parentElement
    if (!el || !box) return
    const over = (e: Element | null) => !!e && e.scrollWidth > e.clientWidth
    return watchSize(box, () => {
      const headClipped = over(el)
      setClipped(headClipped || over(el.nextElementSibling))
      const head = el.textContent ?? ''
      const room = headClipped && el.clientWidth > 0 ? Math.floor(el.clientWidth / (el.scrollWidth / head.length)) : 0
      setCut(shared && headClipped ? cutSharedPrefix(head, room) + (el.nextElementSibling?.textContent ?? '') : null)
    })
  }, [value, shared])
  const tip = hidesSome && !copied ? whole : undefined
  const text = (
    <>
      <span ref={headRef} className="mono-value-head" data-split={tail ? true : undefined}>
        {wrap
          ? head.split(/(?<=[/\\])/).map((segment, i) => (<span key={i} className="mono-value-seg"> {segment} </span>))
          : head}
      </span>
      {tail && (<span className="mono-value-tail" style={tailCh ? { width: `${tailCh}ch` } : undefined}> {tail} </span>)}
    </>
  )
  return (
    <span className="mono-value" data-wrap={wrap || undefined} style={{ minWidth, fontSize: fz, color: c }}>
      {href ? (<a href={href} target="_blank" rel="noreferrer" className="mono-value-text" data-tip={tip} data-tip-mono=""> {text} </a>) : (
        <span className="mono-value-text" data-cut={cut ?? undefined} data-tip={tip} data-tip-mono="" tabIndex={hidesSome && !copy && focusable ? 0 : undefined}>{text}</span>
      )}
      {copy && (
        <Tooltip label={t`Copied`} opened={copied} events={{ hover: false, focus: false, touch: false }}>
          <ActionIcon
            className="mono-value-copy" data-copied={copied || undefined} size="xs" variant="subtle" color={copied ? 'var(--ok)' : 'var(--neutral)'}
            aria-label={copied ? t`Copied` : t`Copy ${whole}`} data-tip={tip} data-tip-mono="" onClick={() => void copyValue(whole).then((ok) => { if (ok) announce(t`Copied`) }) }
          >
            <span className="mono-value-copy-icons" data-copied={copied || undefined} aria-hidden="true">
              <IconCopy size={13} className="mono-value-copy-icon is-copy" />
              <IconCheck size={13} className="mono-value-copy-icon is-check" />
            </span>
          </ActionIcon>
        </Tooltip>
      )}
    </span>
  )
}
