import { useLayoutEffect, useRef } from 'react'
import { Center, Loader, type MantineSize } from '@mantine/core'

const WAIT_MS = 200
const HANDOFF_MS = 50
let lastGoneAt = Number.NEGATIVE_INFINITY
let lastStartedAt = 0

export function DelayedLoader({ py = 80, size }: { py?: number; size?: MantineSize | number }) {
  const ref = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    const now = performance.now()
    const started = now - lastGoneAt < HANDOFF_MS ? lastStartedAt : now
    if (ref.current && started < now) ref.current.style.animationDelay = `${Math.round(WAIT_MS - (now - started))}ms`
    return () => { lastGoneAt = performance.now(); lastStartedAt = started }
  }, [])
  return <Center ref={ref} py={py} className="delayed-fallback"> <Loader size={size} /> </Center>
}
