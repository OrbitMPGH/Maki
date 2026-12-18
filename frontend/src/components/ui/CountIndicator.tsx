import { forwardRef, useEffect, useRef } from 'react'
import type { ReactNode } from 'react'
import { Indicator } from '@mantine/core'
import type { IndicatorProps } from '@mantine/core'
import { useMergedRef } from '@mantine/hooks'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_CSS, pacedMs } from '../../lib/motion'

/**
 * The unread or in-progress count on an icon button: one pill shape, size and placement for every
 * icon that carries a number, hidden at zero. The offset tucks it onto the glyph's corner rather
 * than the button's, so it never pokes past the row it sits in. It sits inside Tooltip and
 * Popover.Target, so the ref and the props they inject pass through to the Indicator. The number is
 * hidden from assistive tech: the button inside carries the count in its own accessible name.
 */
export const CountIndicator = forwardRef<
  HTMLDivElement,
  Omit<IndicatorProps, 'label' | 'disabled'> & {
    count: number
    tone?: 'brand' | 'warn' | 'danger'
    children: ReactNode
  }
>(function CountIndicator({ count, tone = 'brand', children, className, ...rest }, ref) {
  const hostRef = useRef<HTMLDivElement>(null)
  const mergedRef = useMergedRef(ref, hostRef)
  const prevCountRef = useRef(count)
  const animRef = useRef<Animation | null>(null)

  useEffect(() => {
    const prev = prevCountRef.current
    prevCountRef.current = count
    if (count <= prev || count <= 0 || reduceMotion()) return
    const badge = hostRef.current?.querySelector<HTMLElement>('.mantine-Indicator-indicator')
    if (!badge || typeof badge.animate !== 'function') return
    animRef.current?.cancel()
    // Animate the individual `scale` property so Mantine's `transform: translate(...)` stays intact.
    animRef.current = badge.animate(
      [{ scale: '1' }, { scale: '1.22', offset: 0.35 }, { scale: '1' }],
      { duration: pacedMs(DUR.slide), easing: EASE_CSS },
    )
  }, [count])

  useEffect(() => () => animRef.current?.cancel(), [])

  return (
    <Indicator
      ref={mergedRef}
      size={16}
      offset={5}
      withBorder
      // Sized to the icon it decorates, so the count stays on its corner outside a flex row too.
      inline
      {...rest}
      label={<span aria-hidden="true">{count > 99 ? '99+' : count}</span>}
      disabled={count <= 0}
      className={className ? `count-indicator ${className}` : 'count-indicator'}
      data-tone={tone}
    >
      {children}
    </Indicator>
  )
})
