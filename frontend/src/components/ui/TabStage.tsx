import {
  Activity,
  Suspense,
  useContext,
  useDeferredValue,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type ComponentPropsWithRef,
  type ReactNode,
  type Ref,
} from 'react'
import { MantineThemeProvider, useProps, useTabsContext, type MantineThemeOverride, type PortalProps } from '@mantine/core'
import { useMergedRef } from '@mantine/hooks'
import { UNSAFE_LocationContext as LocationContext } from 'react-router-dom'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { forgetFailedLoads } from '../../lib/retryableLazy'
import { LOADING, TAB_SHOWN, TabStateContext, type TabState } from '../../lib/tabStage'
import { SectionErrorBoundary } from '../SectionErrorBoundary'
import { DelayedLoader } from './DelayedLoader'

/** How long the old body stands in for a new one that has nothing but placeholders yet. */
const WAIT_MS = 200

interface OldBody {
  value: string
  /** What it drew last. The same element again, so React leaves it as it is. */
  node: ReactNode
  /** The switch it goes with. */
  turn: number
}

interface Stage {
  value: string
  /** Drawn, but not on show: the first of `old` still is. */
  coming: boolean
  old: OldBody[]
  /** With `keep`: the ones opened before, hidden. */
  kept: OldBody[]
  /** Names the latest switch. 0 once there is nothing to play. */
  turn: number
  fades: boolean
}

let turns = 0

const settled = (value: string, kept: OldBody[] = []): Stage => ({ value, coming: false, old: [], kept, turn: 0, fades: false })

/** Takes these off the page once they have faded, or puts them away with `keep`. */
function putAway(now: Stage, bodies: OldBody[], keep: boolean): Stage {
  if (bodies.length === 0) return now
  return {
    ...now,
    old: now.old.filter((body) => !bodies.includes(body)),
    kept: keep ? [...now.kept, ...bodies] : now.kept,
  }
}

function switchTo(now: Stage, value: string, node: ReactNode): Stage {
  const turn = ++turns
  const shown = now.coming ? now.old[0] : { value: now.value, node }
  const leaving = now.coming ? now.old.slice(1) : now.old
  // Back to the body that never left.
  if (shown.value === value) return { ...now, value, coming: false, old: leaving, turn, fades: false }
  const others = (bodies: OldBody[]) => bodies.filter((body) => body.value !== value)
  return { value, coming: true, old: [{ ...shown, turn }, ...others(leaving)], kept: others(now.kept), turn, fades: true }
}

const isWaiting = (body: Element) => body.childElementCount === 0 || body.querySelector(LOADING) !== null

const clear = (body: HTMLElement) => {
  for (const run of body.getAnimations?.() ?? []) run.cancel()
  body.style.transform = ''
  body.style.clipPath = ''
  body.style.opacity = ''
}

/** Firefox paints the first frame of a new body about 60 ms late; on the usual curve the fade was over by then. */
const fadeInEase = () =>
  typeof CSS !== 'undefined' && CSS.supports?.('-moz-appearance', 'none') ? 'ease-out' : EASE_MOVE_CSS

const fadeIn = (body: HTMLElement) =>
  body.animate({ opacity: [0, 1] }, { duration: pacedMs(DUR.medium), easing: fadeInEase() })

const canFade = (body: HTMLElement) => !reduceMotion() && typeof body.animate === 'function'

export interface TabStageProps {
  /** The open tab. */
  value: string
  /** The body of the open tab. Draw only that one. */
  children: ReactNode
  /** Inside Mantine's `<Tabs>`, in place of `<Tabs.Panel>`: the body is the open tab's panel. Or the role it has instead. */
  panel?: boolean | 'region'
  /** The first body fades in too, for a stage that takes the place of something else on the page. */
  enter?: boolean
  /** Fades the open body in again when it changes: the same tab shows something else. */
  again?: unknown
  /** Bodies stay mounted once opened, hidden, with what was typed or unfolded in them. Else they start afresh each time. */
  keep?: boolean
  className?: string
  bodyClassName?: string
  ref?: Ref<HTMLDivElement>
  /** After a switch, once the new body is on show and before that is painted. The place to scroll to something in it. */
  onShown?: (value: string) => void
}

/**
 * The body of the open tab, on a page or in a window. The one before stays until the new one has
 * something to draw, or for 200 ms, and then they cross-fade in one grid cell, so there is never an
 * empty frame and the page keeps its height until both are done.
 *
 * A body says it is waiting with what it draws: a Skeleton, `aria-busy`, a suspended chunk, or nothing.
 * The old one is out of reach (`inert`, `useTabState`) and isn't drawn again by its parent.
 */
export function TabStage({
  value,
  children,
  panel = false,
  enter = false,
  again,
  keep = false,
  className,
  bodyClassName,
  ref,
  onShown,
}: TabStageProps) {
  const root = useRef<HTMLDivElement>(null)
  const merged = useMergedRef(root, ref)
  const [stage, setStage] = useState<Stage>(() => (enter ? { ...settled(value), turn: ++turns, fades: true } : settled(value)))
  /** What the open body drew last, for when it becomes the old one. */
  const drawn = useRef(children)
  // The press is answered first, and the new body drawn after it.
  const wanted = useDeferredValue(value)
  if (wanted === value && value !== stage.value) setStage(switchTo(stage, value, drawn.current))

  const open = value === stage.value
  useLayoutEffect(() => {
    if (open) drawn.current = children
  })
  const latest = useRef({ onShown })
  useLayoutEffect(() => {
    latest.current = { onShown }
  })

  useLayoutEffect(() => {
    const body = root.current?.firstElementChild
    if (!stage.coming || !body) return
    const show = () => setStage((now) => (now === stage ? { ...stage, coming: false } : now))
    if (!isWaiting(body)) {
      show()
      return
    }
    const observer = new MutationObserver(() => {
      if (!isWaiting(body)) show()
    })
    observer.observe(body, { childList: true, subtree: true, attributeFilter: ['aria-busy'] })
    const timer = setTimeout(show, WAIT_MS)
    return () => {
      observer.disconnect()
      clearTimeout(timer)
    }
  }, [stage])

  const played = useRef(0)
  const mounted = useRef(false)
  useLayoutEffect(() => {
    const el = root.current
    if (!el || stage.coming) return
    const first = !mounted.current
    mounted.current = true
    if (first) say(el, stage.value)
    if (stage.turn === 0 || played.current === stage.turn) return
    const { turn } = stage
    played.current = turn
    const [body, ...others] = [...el.children] as HTMLElement[]
    const released = stage.old[0]?.turn === turn ? others[0] : undefined
    clear(body)
    let gone = false

    if (!first) {
      // The page scrolls as it would with the old body gone already, and what is still seen of that one stays put.
      const top = released?.getBoundingClientRect().top ?? 0
      el.toggleAttribute('data-alone', true)
      latest.current.onShown?.(stage.value)
      say(el, stage.value)
      let shift = 0
      const holdStill = () => {
        const off = released ? top - released.getBoundingClientRect().top : 0
        if (!released || Math.abs(off) <= 0.5) return
        shift += off
        released.style.transform = `translateY(${shift}px)`
        // Not over the header that came back into sight.
        released.style.clipPath = shift < 0 ? `inset(${-shift}px -100vmax -100vmax)` : ''
      }
      holdStill()
      el.toggleAttribute('data-alone', false)
      // The new body can go on to its place for a few frames more (the chapter list does). Asked for in a
      // microtask, so each frame runs after the one that scrolls.
      const follow = () => {
        if (gone || played.current !== turn || !released?.isConnected) return
        holdStill()
        requestAnimationFrame(follow)
      }
      if (released) queueMicrotask(() => requestAnimationFrame(follow))
    }

    const done = () => {
      gone = true
      setStage((now) => putAway(now, now.old.filter((old) => old.turn === turn), keep))
    }
    if (!canFade(body)) {
      done()
      return
    }
    const fades: Animation[] = []
    if (stage.fades) fades.push(fadeIn(body))
    if (released) {
      const { opacity } = getComputedStyle(released)
      fades.push(
        released.animate(
          { opacity: [opacity, 0] },
          { duration: pacedMs(DUR.fast), easing: EASE_MOVE_CSS, fill: 'forwards' },
        ),
      )
    }
    // Both, so the page keeps its height until the new one stands. Hold opacity at 0 before
    // cancelling fill:forwards animations so the old body never flashes back to 1 before unmount.
    if (released) {
      void Promise.allSettled(fades.map((fade) => fade.finished)).then(() => {
        if (released.dataset.tabBody === 'gone') released.style.opacity = '0'
        for (const fade of fades) fade.cancel()
        done()
      })
    } else if (stage.old.some((old) => old.turn === turn)) {
      done()
    }
  }, [stage, keep])

  const wasAgain = useRef(again)
  useLayoutEffect(() => {
    if (wasAgain.current === again) return
    wasAgain.current = again
    const body = root.current?.firstElementChild
    if (body instanceof HTMLElement && canFade(body)) fadeIn(body)
  }, [again])

  // Also when a kept page is put away, so it comes back at rest.
  useLayoutEffect(() => {
    const el = root.current
    return () => {
      for (const body of el?.children ?? []) clear(body as HTMLElement)
      setStage((now) => (now.coming || now.old.length > 0 ? settled(now.value, putAway(now, now.old, keep).kept) : now))
    }
  }, [keep])

  const bodyClass = bodyClassName ? `tab-body ${bodyClassName}` : 'tab-body'
  const Body = panel ? PanelBody : PlainBody
  const role = panel === 'region' ? 'region' : 'tabpanel'
  const draw = (tab: string, node: ReactNode, state: TabState, hidden = false) => {
    const away = state !== 'here'
    return (
      <Body
        key={tab}
        tab={tab}
        role={panel && !away ? role : undefined}
        className={bodyClass}
        data-tab-body={state}
        inert={away}
        aria-hidden={away || undefined}
        hidden={hidden}
      >
        <TabStateContext value={state}>
          <HeldLocation held={state === 'gone'}>
            <SectionErrorBoundary onError={forgetFailedLoads}>
              <Suspense
                fallback={
                  <div aria-busy>
                    <DelayedLoader />
                  </div>
                }
              >
                {keep ? (
                  <WindowHost hidden={hidden}>
                    <Activity mode={hidden ? 'hidden' : 'visible'}>{node}</Activity>
                  </WindowHost>
                ) : (
                  node
                )}
              </Suspense>
            </SectionErrorBoundary>
          </HeldLocation>
        </TabStateContext>
      </Body>
    )
  }

  return (
    <div ref={merged} className={className ? `tab-stage ${className}` : 'tab-stage'} data-tab-stage>
      {/* The open one first, so a search of the page for an id or a field finds that one. */}
      {[
        draw(stage.value, open ? children : drawn.current, stage.coming ? 'coming' : open ? 'here' : 'gone'),
        ...stage.old.map((body) => draw(body.value, body.node, 'gone')),
        ...stage.kept.map((body) => draw(body.value, body.node, 'gone', true)),
      ]}
    </div>
  )
}

/**
 * Where the windows of a kept body are drawn, hidden with it, as KeptPages does for a page: Activity doesn't reach
 * into a portal, and a window on its way out as the body is put away would stay over the next one for good.
 */
function WindowHost({ hidden, children }: { hidden: boolean; children: ReactNode }) {
  const { target: outer } = useProps('Portal', null, {} as PortalProps)
  const [host] = useState(() => document.createElement('div'))
  useLayoutEffect(() => {
    // Last, so a window opened from a body that is in a window itself lies over that one.
    const parent = outer instanceof HTMLElement ? outer : document.body
    parent.append(host)
    return () => host.remove()
  }, [host, outer])
  useLayoutEffect(() => {
    host.style.display = hidden ? 'none' : ''
  }, [host, hidden])
  const theme = useMemo<MantineThemeOverride>(
    () => ({ components: { Portal: { defaultProps: (): Partial<PortalProps> => ({ target: host }) } } }),
    [host],
  )
  return <MantineThemeProvider theme={theme}>{children}</MantineThemeProvider>
}

function say(stage: HTMLElement, value: string) {
  stage.dispatchEvent(new CustomEvent(TAB_SHOWN, { bubbles: true, detail: value }))
}

type BodyProps = ComponentPropsWithRef<'div'> & { tab: string }

function PlainBody({ tab: _tab, ...div }: BodyProps) {
  return <div {...div} />
}

/** The part of Mantine's Tabs.Panel that ties it to its tab. */
function PanelBody({ tab, role, ...div }: BodyProps) {
  const { getPanelId, getTabId, setMountedPanel } = useTabsContext()
  useEffect(() => {
    setMountedPanel(tab, true)
    return () => setMountedPanel(tab, false)
  }, [tab, setMountedPanel])
  return <div {...div} role={role} id={role && getPanelId(tab)} aria-labelledby={role && getTabId(tab)} />
}

/** A body on its way out keeps the address it was drawn for, or it would follow the new tab's. */
function HeldLocation({ held, children }: { held: boolean; children: ReactNode }) {
  const live = useContext(LocationContext)
  const kept = useRef(live)
  if (!held) kept.current = live
  return <LocationContext value={kept.current}>{children}</LocationContext>
}
