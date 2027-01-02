import { useLayoutEffect, useRef, useState, type CSSProperties } from 'react'
import { UnstyledButton } from '@mantine/core'
import { reduceMotion } from '../../lib/a11yPrefs'
import { IconChevronDown } from '../../lib/icons'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'

/**
 * A text cut after some lines that opens on a press, or closed to its `name` alone. One that fits is plain
 * text with nothing to press.
 */
export function FoldedText({
  text,
  lines,
  name,
  closed = false,
  className,
}: {
  text: string
  lines: number
  /** What the text is ("Synopsis"): all there is to see while `closed`. */
  name: string
  closed?: boolean
  className?: string
}) {
  const [open, setOpen] = useState(false)
  const [cut, setCut] = useState(closed)
  const body = useRef<HTMLSpanElement>(null)
  const from = useRef<number | null>(null)
  const running = useRef<Animation | null>(null)

  useLayoutEffect(() => {
    const el = body.current
    if (!el || closed || open) return
    const observer = new ResizeObserver(() => setCut(el.scrollHeight > el.clientHeight + 1))
    observer.observe(el)
    return () => observer.disconnect()
  }, [closed, open, text])

  useLayoutEffect(() => {
    const el = body.current
    const before = from.current
    from.current = null
    // A second press while it still moves: the height it has now is read already, and the one it goes to is its own.
    running.current?.cancel()
    running.current = null
    if (!el || before === null || reduceMotion() || typeof el.animate !== 'function') return
    running.current = el.animate(
      { height: [`${before}px`, `${el.offsetHeight}px`], overflow: ['clip', 'clip'] },
      { duration: pacedMs(DUR.slide), easing: EASE_MOVE_CSS },
    )
  }, [open])

  const named = closed && !open
  const content = (
    <span
      ref={body}
      className="requests-folded-text"
      data-open={open || undefined}
      data-named={named || undefined}
      style={{ '--lines': lines } as CSSProperties}
    >
      {named ? name : text}
    </span>
  )
  const classes = className ? `requests-folded ${className}` : 'requests-folded'
  if (!cut && !open) return <div className={classes}>{content}</div>
  return (
    <UnstyledButton
      className={classes}
      aria-expanded={open}
      onClick={() => {
        from.current = body.current?.offsetHeight ?? null
        setOpen(!open)
      }}
    >
      {content}
      <IconChevronDown size={16} className="requests-folded-chevron" aria-hidden />
    </UnstyledButton>
  )
}
