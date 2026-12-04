import { useEffect, useRef } from 'react'

/**
 * What a modal's history entries carry on top of the state below them: its key, the keys of every
 * modal open at that point (bottom first, its own last), and whether it is the step entry.
 */
type ModalState = { modal?: string; modals?: string[]; step?: boolean; idx?: number } | null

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
  /** Backs this module issued for it whose popstate has not arrived yet. */
  pending: number
  /** Closed while one of those was still on its way: it leaves its entry once that lands. */
  closing: boolean
  steps: { current: ModalSteps | undefined }
  onClose: { current: () => void }
}

// Live modals, the most recently opened last. One dispatcher hands each pop to them top down.
const stack: Session[] = []

// Pops this module caused itself. They expire, because a back() that never delivers a popstate
// would otherwise swallow the next real Back.
let ownPops: { expiry: number; session: Session | null }[] = []
let installed = false

function entry(session: Session, step: boolean): ModalState {
  return {
    ...session.below,
    modal: session.key,
    modals: [...(session.below?.modals ?? []), session.key],
    step: step || undefined,
  }
}

function goBack(session: Session | null, delta: number) {
  ownPops.push({ expiry: Date.now() + 1000, session })
  if (session) session.pending++
  window.history.go(-delta)
}

function onPopState(event: PopStateEvent) {
  const now = Date.now()
  ownPops = ownPops.filter((pop) => pop.expiry > now)
  const own = ownPops.shift()
  if (own) {
    event.stopImmediatePropagation()
    const session = own.session
    if (!session) return
    session.pending = Math.max(0, session.pending - 1)
    if (session.closing && session.pending === 0) {
      session.closing = false
      const state = window.history.state as ModalState
      if (state?.modal === session.key) goBack(null, state.step ? 2 : 1)
    }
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
  for (const session of closed) session.onClose.current()
}

/**
 * Gives a large modal a history entry of its own, so the browser's or phone's Back closes it instead
 * of leaving the page. The entry keeps the URL and the router's index, and the pops in and out of it
 * are stopped before the router sees them, so the page underneath never re-renders for them.
 * Closing by button steps back over the entry. A modal left by following a link inside it keeps its
 * entry, which costs one extra Back later rather than a lost page.
 *
 * Modals stack: a pop goes to the topmost open one, and a modal closes only once the history is back
 * below its own entry, so a modal opened over another one (a card in a "Show more" view) steps and
 * closes on its own while the one under it stays.
 *
 * With `steps`, Back first steps back inside the modal (see {@link ModalSteps}) and closes it only
 * once there is nothing left to step back to.
 */
export function useModalHistory(opened: boolean, onClose: () => void, steps?: ModalSteps) {
  const latest = useRef(onClose)
  latest.current = onClose
  const stepsRef = useRef(steps)
  stepsRef.current = steps
  const session = useRef<Session | null>(null)

  useEffect(() => {
    if (!opened) return
    if (!installed) {
      window.addEventListener('popstate', onPopState, true)
      installed = true
    }
    const current: Session = {
      key: `modal-${Date.now()}-${Math.random().toString(36).slice(2)}`,
      below: null,
      open: false,
      stepped: false,
      pending: 0,
      closing: false,
      steps: stepsRef,
      onClose: latest,
    }
    session.current = current

    // A task later, so StrictMode's mount, unmount, mount in development pushes one entry, not two
    // with a step back racing between them.
    const timer = window.setTimeout(() => {
      current.below = window.history.state as ModalState
      window.history.pushState(entry(current, false), '')
      current.open = true
      stack.push(current)
      if (stepsRef.current?.canStepBack) {
        window.history.pushState(entry(current, true), '')
        current.stepped = true
      }
    }, 0)

    return () => {
      window.clearTimeout(timer)
      const at = stack.indexOf(current)
      if (at >= 0) stack.splice(at, 1)
      if (session.current === current) session.current = null
      if (!current.open) return
      current.open = false
      if (current.pending > 0) {
        // A step back is still on its way; going back again now could land past the page.
        current.closing = true
        return
      }
      const state = window.history.state as ModalState
      if (state?.modal === current.key) goBack(null, state.step ? 2 : 1)
    }
  }, [opened])

  const canStepBack = steps?.canStepBack ?? false
  useEffect(() => {
    const current = session.current
    if (!current?.open) return
    const state = window.history.state as ModalState
    if (state?.modal !== current.key) return
    if (canStepBack && !current.stepped) {
      window.history.pushState(entry(current, true), '')
      current.stepped = true
    } else if (!canStepBack && current.stepped && state.step) {
      // Stepped back to the first stop by hand: drop the step entry so the next Back closes.
      current.stepped = false
      goBack(current, 1)
    }
  }, [canStepBack])
}
