import { useEffect, useRef } from 'react'

type ModalState = { modal?: string; modals?: string[]; step?: boolean; idx?: number } | null
export interface ModalSteps { canStepBack: boolean; stepBack: () => boolean }
interface Session {
  key: string; below: ModalState; open: boolean; stepped: boolean; pending: number; closing: boolean;
  steps: { current: ModalSteps | undefined }; onClose: { current: () => void };
}
const stack: Session[] = []
let ownPops: { expiry: number; session: Session | null }[] = []
let installed = false

function entry(session: Session, step: boolean): ModalState {
  return { ...session.below, modal: session.key, modals: [...(session.below?.modals ?? []), session.key], step: step || undefined }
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
    if (!state?.modals?.includes(session.key)) { session.open = false; closed.push(session); continue }
    if (state.modal === session.key) {
      handled = session
      if (state.step) { session.stepped = true } else if (session.stepped) {
        session.stepped = false
        if (session.steps.current?.canStepBack && session.steps.current.stepBack()) { window.history.pushState(entry(session, true), ''); session.stepped = true }
      }
    }
    break
  }
  const lowest = closed[closed.length - 1] ?? handled
  if (lowest && state?.idx === lowest.below?.idx) event.stopImmediatePropagation()
  for (const session of closed) session.onClose.current()
}

export function useModalHistory(opened: boolean, onClose: () => void, steps?: ModalSteps) {
  const latest = useRef(onClose)
  latest.current = onClose
  const stepsRef = useRef(steps)
  stepsRef.current = steps
  const session = useRef<Session | null>(null)
  useEffect(() => {
    if (!opened) return
    if (!installed) { window.addEventListener('popstate', onPopState, true); installed = true }
    const current: Session = {
      key: `modal-${Date.now()}-${Math.random().toString(36).slice(2)}`, below: null, open: false, stepped: false, pending: 0, closing: false, steps: stepsRef, onClose: latest,
    }
    session.current = current
    const timer = window.setTimeout(() => {
      current.below = window.history.state as ModalState
      window.history.pushState(entry(current, false), '')
      current.open = true
      stack.push(current)
      if (stepsRef.current?.canStepBack) { window.history.pushState(entry(current, true), ''); current.stepped = true }
    }, 0)
    return () => {
      window.clearTimeout(timer)
      const at = stack.indexOf(current)
      if (at >= 0) stack.splice(at, 1)
      if (session.current === current) session.current = null
      if (!current.open) return
      current.open = false
      if (current.pending > 0) { current.closing = true; return }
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
    if (canStepBack && !current.stepped) { window.history.pushState(entry(current, true), ''); current.stepped = true } else if (!canStepBack && current.stepped && state.step) { current.stepped = false; goBack(current, 1) }
  }, [canStepBack])
}
