import { useEffect, useRef } from 'react'

// Pops this module caused itself (closing by button steps back over the modal's entry). They expire,
// because a back() that never delivers a popstate would otherwise swallow the next real Back.
let ownPops: number[] = []
let installed = false

function swallowOwnPop(event: PopStateEvent) {
  const now = Date.now()
  ownPops = ownPops.filter((expiry) => expiry > now)
  if (ownPops.shift() !== undefined) event.stopImmediatePropagation()
}

type ModalState = { modal?: string; step?: boolean; idx?: number } | null

/**
 * A modal whose content can step back on its own (the Discover modal's trail of hops). While
 * `canStepBack` is true the modal holds a second history entry, and Back pops it to call `stepBack`
 * instead of closing; `stepBack` returns whether there is still somewhere to step back to.
 */
export interface ModalSteps {
  canStepBack: boolean
  stepBack: () => boolean
}

/**
 * Gives a large modal a history entry of its own, so the browser's or phone's Back closes it instead
 * of leaving the page. The entry keeps the URL and the router's index, and the pops in and out of it
 * are stopped before the router sees them, so the page underneath never re-renders for them.
 * Closing by button steps back over the entry. A modal left by following a link inside it keeps its
 * entry, which costs one extra Back later rather than a lost page.
 *
 * With `steps`, Back first steps back inside the modal (see {@link ModalSteps}) and closes it only
 * once there is nothing left to step back to.
 */
export function useModalHistory(opened: boolean, onClose: () => void, steps?: ModalSteps) {
  const latest = useRef(onClose)
  latest.current = onClose
  const stepsRef = useRef(steps)
  stepsRef.current = steps
  // Shared between the open effect and the step effect: the key of this opening and whether the
  // step entry is the one on top.
  const session = useRef<{ key: string; open: boolean; stepped: boolean } | null>(null)

  useEffect(() => {
    if (!opened) return
    if (!installed) {
      window.addEventListener('popstate', swallowOwnPop, true)
      installed = true
    }
    const key = `modal-${Date.now()}-${Math.random().toString(36).slice(2)}`
    const below = window.history.state as ModalState
    const current = { key, open: false, stepped: false }
    session.current = current

    const onPop = (event: PopStateEvent) => {
      const state = event.state as ModalState
      if (!current.open) return
      if (state?.modal === key) {
        if (state.step) {
          // Forward onto the step entry again: nothing to undo.
          current.stepped = true
          return
        }
        if (current.stepped && stepsRef.current?.canStepBack) {
          current.stepped = false
          if (stepsRef.current.stepBack()) {
            window.history.pushState({ ...below, modal: key, step: true }, '')
            current.stepped = true
          }
        }
        return
      }
      current.open = false
      // Back to the entry this modal was opened over: nothing for the router to do.
      if (state?.idx === below?.idx) event.stopImmediatePropagation()
      latest.current()
    }
    // A task later, so StrictMode's mount, unmount, mount in development pushes one entry, not two
    // with a step back racing between them.
    const timer = window.setTimeout(() => {
      window.history.pushState({ ...below, modal: key }, '')
      current.open = true
      window.addEventListener('popstate', onPop, true)
      if (stepsRef.current?.canStepBack) {
        window.history.pushState({ ...below, modal: key, step: true }, '')
        current.stepped = true
      }
    }, 0)

    return () => {
      window.clearTimeout(timer)
      window.removeEventListener('popstate', onPop, true)
      const state = window.history.state as ModalState
      if (current.open && state?.modal === key) {
        ownPops.push(Date.now() + 1000)
        window.history.go(state.step ? -2 : -1)
      }
      current.open = false
      if (session.current === current) session.current = null
    }
  }, [opened])

  const canStepBack = steps?.canStepBack ?? false
  useEffect(() => {
    const current = session.current
    if (!current?.open) return
    const state = window.history.state as ModalState
    if (canStepBack && !current.stepped) {
      window.history.pushState({ ...state, modal: current.key, step: true }, '')
      current.stepped = true
    } else if (!canStepBack && current.stepped && state?.modal === current.key && state.step) {
      // Stepped back to the first stop by hand: drop the step entry so the next Back closes.
      ownPops.push(Date.now() + 1000)
      window.history.back()
      current.stepped = false
    }
  }, [canStepBack])
}
