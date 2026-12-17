import { useLayoutEffect, useRef } from 'react'
import { Center, Loader, type MantineSize } from '@mantine/core'

/** How long a load may take before the loader shows; the delay `.delayed-fallback` waits out. */
const WAIT_MS = 200
/** A loader that mounts this soon after another left is taking over from it. */
const HANDOFF_MS = 50

// A loader that takes over from another in the same commit (the session check's, then the route
// chunk's) is one wait to the reader, so it carries on from when the first one started instead of
// waiting again and then flashing in just before the page.
let lastGoneAt = Number.NEGATIVE_INFINITY
let lastStartedAt = 0

/**
 * The centred loader for a chunk or setting in flight. It waits out a fast load before it shows and
 * then fades in, so a warm cache never flashes a spinner ahead of the page's own skeleton.
 */
export function DelayedLoader({ py = 80, size }: { py?: number; size?: MantineSize | number }) {
  const ref = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    const now = performance.now()
    const started = now - lastGoneAt < HANDOFF_MS ? lastStartedAt : now
    if (ref.current && started < now) ref.current.style.animationDelay = `${Math.round(WAIT_MS - (now - started))}ms`
    return () => {
      lastGoneAt = performance.now()
      lastStartedAt = started
    }
  }, [])
  return (
    <Center ref={ref} py={py} className="delayed-fallback">
      <Loader size={size} />
    </Center>
  )
}
