import { useLayoutEffect, useRef, useState } from 'react'

export function useStableActions<T extends Record<string, (...args: never[]) => unknown>>(actions: T): T {
  const latest = useRef(actions)
  useLayoutEffect(() => { latest.current = actions })
  const [stable] = useState(() => {
    const out: Record<string, (...args: unknown[]) => unknown> = {}
    for (const key of Object.keys(actions)) { out[key] = (...args) => (latest.current[key] as (...args: unknown[]) => unknown)(...args) }
    return out as unknown as T
  })
  return stable
}
