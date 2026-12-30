import { useCallback, useEffect, useRef } from 'react'
import type { ReaderManifest } from '../../api/reader'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { adaptiveDebug, anchorAtY, isAdaptiveDebugEnabled, type TurnTrigger } from './adaptiveDebug'
import type { ReaderEnhance, ReaderPrefs } from './prefs'
import { STRIP_BOTTOM_EPSILON, type StripAnchor, type StripTracker } from './stripPosition'

// A screen step in continuous mode moves this share of the viewport, so the last lines read stay on
// screen at the top and the eye finds its place again.
const STRIP_STEP_SHARE = 0.85
// A step pressed while the last one is still gliding goes on from where that one is headed.
// Firefox smooth scrolls take ~750-850 ms, so the chain window covers that glide.
const STRIP_STEP_CHAIN_MS = 900
// Same-direction key/tap bounces within this window (e.g. mechanical switch chatter) are ignored
// so a single press cannot chain into a double jump before the first scroll even starts.
const STRIP_STEP_DEBOUNCE_MS = 90
const MAX_STRIP_HISTORY = 64

/** The strip's screen steps, by key or tap: forward, back over the same stops, and out of the chapter at either end. */
export function useStripSteps({
  surface,
  manifest,
  stripTracker,
  first,
  seekVersion,
  prefs,
  fit,
  enhance,
  zoom,
  chrome,
  autoScroll,
  atEnd,
  continuousPastEnd,
  backPastStart,
}: {
  surface: HTMLDivElement | null
  manifest: ReaderManifest | undefined
  stripTracker: StripTracker
  /** The first page shown, as the chapter counts. */
  first: number
  seekVersion: number
  prefs: ReaderPrefs
  /** The fit drawn, which detection may have changed from the one set. */
  fit: ReaderPrefs['fit']
  enhance: ReaderEnhance
  zoom: number
  chrome: boolean
  autoScroll: boolean
  atEnd: boolean
  continuousPastEnd: () => boolean
  /** A step back from the very top. */
  backPastStart: () => void
}) {
  /** Continuous mode's page turn: about a screen down or up, or on into the next or previous chapter at either end. */
  const stripStep = useRef<{
    from: number
    top: number
    fromAnchor: StripAnchor | null
    topAnchor: StripAnchor | null
    at: number
    max: number
    width: number
    height: number
    direction: 1 | -1
    eventTimeStamp?: number
  } | null>(null)
  type StripHistoryStop = { anchor: StripAnchor | null; y: number; max: number }
  const stripHistory = useRef<{ back: StripHistoryStop[]; forward: StripHistoryStop[] }>({ back: [], forward: [] })
  const clearStripStep = useCallback(() => {
    stripStep.current = null
    stripHistory.current.back.length = 0
    stripHistory.current.forward.length = 0
  }, [])
  // Not on the pages shown: steps chain over into a joined chapter like over any gap, and a stop on a
  // page that has gone no longer resolves.
  useEffect(() => {
    clearStripStep()
  }, [clearStripStep, surface, seekVersion, zoom, fit, prefs.scale, prefs.pageGap, prefs.maxWidth, prefs.adaptiveScroll, autoScroll, atEnd])
  useEffect(() => {
    if (!surface) return
    surface.addEventListener('wheel', clearStripStep, { passive: true })
    surface.addEventListener('touchmove', clearStripStep, { passive: true })
    return () => {
      surface.removeEventListener('wheel', clearStripStep)
      surface.removeEventListener('touchmove', clearStripStep)
    }
  }, [surface, clearStripStep])

  const stepStrip = useCallback(
    (direction: 1 | -1, trigger: TurnTrigger = { source: 'other' }) => {
      if (!surface) return
      const { clientHeight: height, clientWidth: width, scrollTop } = surface
      const max = surface.scrollHeight - height
      const now = performance.now()
      const last = stripStep.current
      const resolveStop = (anchor: StripAnchor | null, savedTop: number, savedMax: number): number | null => {
        if (anchor) {
          const resolved = stripTracker.resolveAnchor?.(anchor) ?? null
          return resolved === null ? null : Math.max(0, Math.min(max, resolved))
        }
        return savedMax === max ? Math.max(0, Math.min(max, savedTop)) : null
      }
      const sameViewport = Boolean(last && last.height === height && last.width === width)
      const liveLastFrom = sameViewport ? resolveStop(last!.fromAnchor, last!.from, last!.max) : null
      const liveLastTop = sameViewport ? resolveStop(last!.topAnchor, last!.top, last!.max) : null
      const sameLayout = sameViewport && liveLastFrom !== null && liveLastTop !== null
      const arrived = sameLayout && Math.abs(scrollTop - liveLastTop!) <= STRIP_BOTTOM_EPSILON
      const sameEvent =
        last &&
        last.direction === direction &&
        trigger.timeStamp !== undefined &&
        last.eventTimeStamp !== undefined &&
        trigger.timeStamp === last.eventTimeStamp
      const bounced =
        last &&
        last.direction === direction &&
        !arrived &&
        now - last.at < STRIP_STEP_DEBOUNCE_MS
      if (sameEvent || bounced) {
        if (isAdaptiveDebugEnabled()) {
          adaptiveDebug.recordEvent('step-debounced', {
            direction,
            msSinceLast: Math.round((now - last!.at) * 10) / 10,
            sameEvent: Boolean(sameEvent),
            bounced: Boolean(bounced),
            trigger,
            lastEventTimeStamp: last!.eventTimeStamp ?? null,
          })
        }
        return
      }
      const chained = sameLayout && now - last!.at < STRIP_STEP_CHAIN_MS &&
        scrollTop >= Math.min(liveLastFrom!, liveLastTop!) - STRIP_BOTTOM_EPSILON &&
        scrollTop <= Math.max(liveLastFrom!, liveLastTop!) + STRIP_BOTTOM_EPSILON
      const from = chained ? liveLastTop! : scrollTop
      if (direction > 0 && from >= max - STRIP_BOTTOM_EPSILON) {
        clearStripStep()
        continuousPastEnd()
        return
      }
      if (direction < 0 && from <= 0) {
        clearStripStep()
        backPastStart()
        return
      }
      if (!(arrived || chained)) {
        stripHistory.current.back.length = 0
        stripHistory.current.forward.length = 0
      }
      const debug = isAdaptiveDebugEnabled()
      const beforeTopAnchor = debug ? anchorAtY(surface, scrollTop, first) : null
      const beforeBottomAnchor = debug ? anchorAtY(surface, scrollTop + height, first) : null
      const fallback = Math.min(max, Math.max(0, from + direction * height * STRIP_STEP_SHARE))
      let historyTarget: number | undefined
      if (prefs.adaptiveScroll && (arrived || chained)) {
        const popStack = direction < 0 ? stripHistory.current.back : stripHistory.current.forward
        const entry = popStack.pop()
        if (entry) {
          const resolved = resolveStop(entry.anchor, entry.y, entry.max)
          if (resolved !== null && (resolved - from) * direction > STRIP_BOTTOM_EPSILON) {
            historyTarget = resolved
          } else {
            popStack.length = 0
          }
        }
      }
      const reversing = historyTarget !== undefined
      if (debug) adaptiveDebug.takeLastGutterPlan()
      const framed = reversing ? undefined : (prefs.adaptiveScroll ? stripTracker.framedTarget?.(from, direction, max) : undefined)
      const top = historyTarget ?? framed ?? fallback
      const fromAnchor = stripTracker.anchorAt?.(from) ?? null
      const topAnchor = stripTracker.anchorAt?.(top) ?? null
      if (prefs.adaptiveScroll && Math.abs(top - from) > STRIP_BOTTOM_EPSILON) {
        const pushStack = direction > 0 ? stripHistory.current.back : stripHistory.current.forward
        if (!reversing) {
          const oppStack = direction > 0 ? stripHistory.current.forward : stripHistory.current.back
          oppStack.length = 0
        }
        pushStack.push({ anchor: fromAnchor, y: from, max })
        if (pushStack.length > MAX_STRIP_HISTORY) pushStack.shift()
      }
      const behavior = scrollBehavior()
      stripStep.current = { from, top, fromAnchor, topAnchor, at: now, max, width, height, direction, eventTimeStamp: trigger.timeStamp }
      stripTracker.abandonSeek?.()
      surface.scrollTo({ top, behavior })
      if (debug) {
        const gutters = adaptiveDebug.takeLastGutterPlan()
        const plannedSkipPx = direction > 0 ? top - (from + height) : from - (top + height)
        adaptiveDebug.recordTurn(surface, first, {
          at: Math.round(now * 10) / 10,
          chapterId: manifest?.chapterId ?? null,
          seriesTitle: manifest?.seriesTitle ?? null,
          chapterLabel: manifest?.label ?? null,
          trigger,
          direction,
          prefs: {
            fit,
            scale: prefs.scale,
            pageGap: prefs.pageGap,
            adaptiveScroll: prefs.adaptiveScroll,
            enhance,
            zoom,
            chrome,
            scrollBehavior: behavior,
          },
          before: {
            scrollTop: Math.round(scrollTop * 10) / 10,
            clientHeight: height,
            clientWidth: width,
            scrollHeight: surface.scrollHeight,
            max,
            topAnchor: beforeTopAnchor,
            bottomAnchor: beforeBottomAnchor,
          },
          step: {
            last: last ? { ...last } : null,
            sameLayout,
            arrived,
            chained,
            reversing,
            from: Math.round(from * 10) / 10,
            fallback: Math.round(fallback * 10) / 10,
            target: Math.round(top * 10) / 10,
            usedFallback: !reversing && framed === undefined,
            plannedDelta: Math.round((top - from) * 10) / 10,
            plannedSkipPx: Math.round(plannedSkipPx * 10) / 10,
          },
          gutters,
        })
      }
    },
    [surface, continuousPastEnd, manifest, backPastStart, clearStripStep, prefs.adaptiveScroll, prefs.scale, prefs.pageGap, stripTracker, first, fit, enhance, zoom, chrome],
  )

  return { stepStrip, clearStripStep }
}
