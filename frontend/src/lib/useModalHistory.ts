import { useCallback, useEffect, useRef } from 'react'
import type { To } from 'react-router-dom'

/**
 * What a modal's history entries carry on top of the state below them: its key, the keys of every
 * modal open at that point (bottom first, its own last), and whether it is the step entry.
 */
type ModalState = { modal?: string; modals?: string[]; step?: boolean; idx?: number } | null
const topState = () => window.history.state as ModalState

/**
 * A modal whose content can step back on its own (the Discover modal's trail of hops). While
 * `canStepBack` is true the modal holds a second history entry, and Back pops it to call `stepBack`
 * instead of closing; `stepBack` returns whether there is still somewhere to step back to.
 */
export interface ModalSteps {
  canStepBack: boolean
  stepBack: () => boolean
}

interface Session {
  key: string
  below: ModalState
  /** Its entry is pushed and it has not closed. */
  open: boolean
  /** The step entry is the one on top. */
  stepped: boolean
  steps: { current: ModalSteps | undefined }
  onClose: { current: () => void | false }
}

// Live modals, the most recently opened last. One dispatcher hands each pop to them top down.
const stack: Session[] = []

// Pops this module caused itself. They expire, because a back() that never delivers a popstate
// would otherwise swallow the next real Back.
let ownPops: number[] = []
/** What has to wait until those have landed: going somewhere now could end up on either side of them. */
const waiting: (() => void)[] = []
/** Closed windows whose entries are still in the history, with how many each has. */
const left = new Map<string, number>()
/** The page's own entry changed (a filter in the address) while a window's entry lay over it. */
let carried: { state: object; url: string } | null = null
let installed = false

function entry(session: Session, step: boolean): ModalState {
  return {
    ...session.below,
    modal: session.key,
    modals: [...(session.below?.modals ?? []), session.key],
    step: step || undefined,
  }
}

function install() {
  if (installed) return
  window.addEventListener('popstate', onPopState, true)
  installed = true
}
// As the module loads, ahead of the router's listener and the leave guard's (useLeaveGuard).
if (typeof window !== 'undefined') install()

function goBack(delta: number) {
  install()
  ownPops.push(Date.now() + 1000)
  window.history.go(-delta)
}

const popsUnderWay = () => {
  const now = Date.now()
  ownPops = ownPops.filter((expiry) => expiry > now)
  return ownPops.length > 0
}

function runWaiting() {
  while (waiting.length > 0 && !popsUnderWay()) waiting.shift()!()
}

/** Runs once every step back of this module's own has landed: at once when there is none. */
function whenStill(run: () => void) {
  if (waiting.length === 0 && !popsUnderWay()) return run()
  waiting.push(run)
  window.setTimeout(runWaiting, 1010)
}

/** Steps back over the entries that closed windows left on top, all in one go. */
function leaveEntries() {
  const state = topState()
  const keys = state?.modals ?? []
  let count = 0
  for (let i = keys.length - 1; i >= 0 && left.has(keys[i]); i--) {
    count += i === keys.length - 1 ? (state?.step ? 2 : 1) : left.get(keys[i])!
    left.delete(keys[i])
  }
  if (keys.length === 0) left.clear()
  if (count > 0) goBack(count)
}

/** Gives the entry just landed on what the page wrote while a window's entry lay over it. */
function carryDown() {
  const at = topState()
  if (carried && at?.idx === (carried.state as { idx?: number }).idx) {
    window.history.replaceState({ ...carried.state, modal: at?.modal, modals: at?.modals, step: at?.step }, '', carried.url)
  }
  if (!at?.modals?.length) carried = null
}

function enter(session: Session) {
  session.below = topState()
  window.history.pushState(entry(session, false), '')
  session.open = true
  session.stepped = false
  syncSteps(session)
}

/** Holds a second entry while the modal can step back inside itself, and drops it once it can't. */
function syncSteps(session: Session) {
  const state = topState()
  if (!session.open || state?.modal !== session.key) return
  const can = session.steps.current?.canStepBack ?? false
  if (can && !session.stepped) {
    window.history.pushState(entry(session, true), '')
    session.stepped = true
  } else if (!can && session.stepped && state.step) {
    // Stepped back to the first stop by hand: drop the step entry so the next Back closes.
    session.stepped = false
    goBack(1)
  }
}

function onPopState(event: PopStateEvent) {
  if (popsUnderWay()) {
    ownPops.shift()
    event.stopImmediatePropagation()
    carryDown()
    runWaiting()
    // A window opened over this one may have been on top when it took a step.
    if (!popsUnderWay()) stack.filter((session) => session.open).forEach(syncSteps)
    return
  }

  const state = event.state as ModalState
  const closed: Session[] = []
  let handled: Session | null = null
  for (let i = stack.length - 1; i >= 0; i--) {
    const session = stack[i]
    if (!session.open) continue
    if (!state?.modals?.includes(session.key)) {
      // Back past this modal's entry: it closes, and the one below gets the same look.
      session.open = false
      closed.push(session)
      continue
    }
    if (state.modal === session.key) {
      handled = session
      if (state.step) {
        // Forward onto the step entry again: nothing to undo.
        session.stepped = true
      } else if (session.stepped) {
        session.stepped = false
        if (session.steps.current?.canStepBack && session.steps.current.stepBack()) {
          window.history.pushState(entry(session, true), '')
          session.stepped = true
        }
      }
    }
    // At or above this modal's entry, so nothing below it moves.
    break
  }

  const lowest = closed[closed.length - 1] ?? handled
  // Back onto an entry of the page the modals were opened over: nothing for the router to do.
  if (lowest && state?.idx === lowest.below?.idx) event.stopImmediatePropagation()
  if (lowest) carryDown()
  for (let i = 0; i < closed.length; i++) {
    if (closed[i].onClose.current() !== false) continue
    // It stays: its entry goes back, and those of the windows under it, which were never asked.
    closed.slice(i).reverse().forEach(enter)
    break
  }
}

/**
 * Keeps the app's own steps through the history apart from the entries of open windows. A link followed
 * inside a window takes the place of the window's entry, so one Back from the new page is the page the
 * window was on. An address the page rewrites under a window is kept for the page's own entry as well.
 */
export function mindModalEntries(history: {
  push: (to: To, state?: unknown) => void
  replace: (to: To, state?: unknown) => void
  go: (delta: number) => void
}) {
  const { push, replace, go } = history
  // A reload with a window open keeps the window's entry but not the window: the next Back would do nothing.
  const kept = topState()
  if (kept?.modals?.length) {
    // The page's own entry may still have the address from before the window.
    carried = { state: { ...kept, modal: undefined, modals: undefined, step: undefined }, url: window.location.href }
    goBack(kept.modals.length + (kept.step ? 1 : 0))
  }
  /** The entries above the page's own. Their windows no longer count on them. */
  const forgetEntries = () => {
    const state = topState()
    let count = 0
    for (const key of state?.modals ?? []) {
      const session = stack.find((s) => s.key === key)
      count += key === state?.modal ? (state.step ? 2 : 1) : session ? (session.stepped ? 2 : 1) : (left.get(key) ?? 1)
      if (session) session.open = false
    }
    left.clear()
    return count
  }
  history.push = (to, state) =>
    whenStill(() => {
      const count = forgetEntries()
      if (count === 0) return push(to, state)
      const place = () => {
        carried = null
        // The router's own push, which counts one up from the page's entry, written over the window's.
        window.history.pushState = (data, unused, url) => window.history.replaceState(data, unused, url)
        try {
          push(to, state)
        } finally {
          Reflect.deleteProperty(window.history, 'pushState')
        }
      }
      if (count === 1) return place()
      goBack(count - 1)
      whenStill(place)
    })
  history.replace = (to, state) =>
    whenStill(() => {
      const above = topState()
      replace(to, state)
      if (!above?.modal) return
      const written = topState()!
      carried = { state: written, url: window.location.href }
      for (const { below } of stack) if (below) Object.assign(below, written)
      window.history.replaceState({ ...written, modal: above.modal, modals: above.modals, step: above.step }, '')
    })
  history.go = (delta) => whenStill(() => go(delta < 0 ? delta - forgetEntries() : delta))
}

/**
 * Gives a large modal a history entry of its own, so the browser's or phone's Back closes it instead
 * of leaving the page. The entry keeps the URL and the router's index, and the pops in and out of it
 * are stopped before the router sees them, so the page underneath never re-renders for them.
 * Closing by button steps back over the entry, and a link followed inside the modal takes the entry's
 * place (see {@link mindModalEntries}). `onClose` answers `false` when the modal stays open after all: the
 * entry goes back, so the address and the page are as they were. The returned function puts it back later,
 * for an `onClose` that turned out not to close.
 *
 * Modals stack: a pop goes to the topmost open one, and a modal closes only once the history is back
 * below its own entry, so a modal opened over another one (a card in a "Show more" view) steps and
 * closes on its own while the one under it stays.
 *
 * With `steps`, Back first steps back inside the modal (see {@link ModalSteps}) and closes it only
 * once there is nothing left to step back to.
 */
export function useModalHistory(opened: boolean, onClose: () => void | false, steps?: ModalSteps): () => void {
  const latest = useRef(onClose)
  latest.current = onClose
  const stepsRef = useRef(steps)
  stepsRef.current = steps
  const session = useRef<Session | null>(null)

  useEffect(() => {
    if (!opened) return
    install()
    const current: Session = {
      key: `modal-${Date.now()}-${Math.random().toString(36).slice(2)}`,
      below: null,
      open: false,
      stepped: false,
      steps: stepsRef,
      onClose: latest,
    }
    session.current = current

    // A task later, so StrictMode's mount, unmount, mount in development pushes one entry, not two
    // with a step back racing between them.
    const timer = window.setTimeout(
      () =>
        whenStill(() => {
          if (session.current !== current) return
          stack.push(current)
          enter(current)
        }),
      0,
    )

    return () => {
      window.clearTimeout(timer)
      const at = stack.indexOf(current)
      if (at >= 0) stack.splice(at, 1)
      if (session.current === current) session.current = null
      if (!current.open) return
      current.open = false
      left.set(current.key, current.stepped ? 2 : 1)
      // Once per commit, so that a question and the window under it, closed together, leave together.
      queueMicrotask(() => whenStill(leaveEntries))
    }
  }, [opened])

  const canStepBack = steps?.canStepBack ?? false
  useEffect(() => {
    if (session.current) syncSteps(session.current)
  }, [canStepBack])

  return useCallback(() => {
    const current = session.current
    if (current && !current.open && stack.includes(current)) whenStill(() => enter(current))
  }, [])
}
