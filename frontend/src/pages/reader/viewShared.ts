import { useEffect, useMemo, useRef, useState } from 'react'
import { useCompareKey } from './compareHold'
import { EnhanceScope, presetFor, useEnhanceEngine, type PageEnhance, type StretchedReport } from './enhanceRuntime'
import type { EnhanceFallback, EnhanceMethod, ReaderEnhance } from './prefs'
import type { ServerEnhance } from './useServerEnhance'

export function pageImageUrl(src: string, held: string | undefined, attempt: number) {
  return attempt === 0 ? (held ?? src) : `${src}${src.includes('?') ? '&' : '?'}retry=${attempt}`
}

export function useViewEnhance(
  enhance: ReaderEnhance,
  enhanceMethod: EnhanceMethod,
  enhanceFallback: EnhanceFallback,
  server: ServerEnhance | null,
  urls: string[],
  layout: string,
  onStretched?: StretchedReport,
  onSized?: () => void,
) {
  const enhanceOn = enhance !== 'off'
  const preset = presetFor(enhanceMethod, enhanceFallback)
  const engineState = useEnhanceEngine(enhanceOn && preset !== null)
  const engine = engineState.status === 'ready' ? engineState.engine : null
  useCompareKey(enhanceOn)
  const stretchedRef = useRef(onStretched)
  stretchedRef.current = onStretched
  const sizedRef = useRef(onSized)
  sizedRef.current = onSized
  const [scope] = useState(
    () =>
      new EnhanceScope(
        onSized ? () => sizedRef.current?.() : undefined,
        (wanted, plain) => stretchedRef.current?.(wanted, plain),
      ),
  )
  useEffect(() => {
    scope.attach(engine)
    return () => scope.release()
  }, [scope, engine, urls])
  useEffect(() => () => scope.forgetPages(), [scope, urls])
  const serverOn = server !== null
  const pageEnhance = useMemo<PageEnhance | null>(
    () => ((engine || serverOn) && enhanceOn ? { mode: enhance, preset, engine, scope, layout } : null),
    [engine, serverOn, enhanceOn, enhance, preset, scope, layout],
  )
  return { enhanceOn, scope, pageEnhance }
}
