import { forwardRef, useEffect, useRef } from 'react'
import type { ReactNode } from 'react'
import { Indicator } from '@mantine/core'
import type { IndicatorProps } from '@mantine/core'
import { useMergedRef } from '@mantine/hooks'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_CSS, pacedMs } from '../../lib/motion'

export const CountIndicator = forwardRef<
  HTMLDivElement,
  Omit<IndicatorProps, 'label' | 'disabled'> &  { count: number; tone?: 'brand' | 'warn' | 'danger'; children: ReactNode }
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
    animRef.current = badge.animate([{ scale: '1' }, { scale: '1.22', offset: 0.35 }, { scale: '1' }], { duration: pacedMs(DUR.slide), easing: EASE_CSS })
  }, [count])
  useEffect(() => () => animRef.current?.cancel(), [])
  return (
    <Indicator
      ref={mergedRef} size={16} offset={5} withBorder inline {...rest} label={<span aria-hidden="true">{count > 99 ? '99+' : count}</span>}
      disabled={count <= 0} className={className ? `count-indicator ${className}` : 'count-indicator'} data-tone={tone}
    >
      {children}
    </Indicator>
  )
})
