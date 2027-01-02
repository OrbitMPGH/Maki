import { Component, Suspense, useCallback, useEffect, useMemo, useRef, useState, type ReactElement, type ReactNode } from 'react'
import { t as now } from '@lingui/core/macro'
import { forgetFailedLoads } from '../lib/retryableLazy'
import { notifications } from '../lib/toast'
import { openWindows, WindowGate } from './ui/windowGate'

/** Shows the standard load-failure toast when an on-demand chunk fails to import. */
export function notifyLazyLoadFailed() {
  notifications.show({
    color: 'var(--danger)',
    message: now`This part of Maki didn't load. Check the connection and open it again.`,
  })
}

/** Renders nothing once a child throws (a chunk that failed to load), instead of unmounting the app. */
export class LazyBoundary extends Component<{ children: ReactNode; onError: () => void }, { failed: boolean }> {
  state = { failed: false }

  static getDerivedStateFromError() {
    return { failed: true }
  }

  componentDidCatch(error: unknown) {
    console.error('Lazy component failed to load', error)
    this.props.onError()
  }

  render() {
    return this.state.failed ? null : this.props.children
  }
}

/** Mantine gives the focus back from a 10 ms timer that unmounting cancels, and with motion off the exit ends at once. */
const FOCUS_RETURN_MS = 50

/**
 * Mounts an overlay on its first open and keeps it mounted, so its close transition runs. Also for
 * an overlay that is not lazy but should not sit mounted while closed. `children` gets `committed`,
 * false on the overlay's first commit: a Mantine modal or menu that mounts already open skips its
 * enter transition, so the caller holds it closed until then. Passing `onExited` to the overlay's
 * exit callback (`onExitTransitionEnd`) unmounts it again once it has closed.
 * If the overlay fails to load, a toast says so, `onFailed` runs (reset the lazy, close) and the next
 * open tries again.
 */
export function LazyOverlay({
  open,
  onFailed,
  children,
}: {
  open: boolean
  onFailed?: () => void
  children: (committed: boolean, onExited: () => void) => ReactNode
}) {
  const [wanted, setWanted] = useState(false)
  const [committed, setCommitted] = useState(false)
  const [failed, setFailed] = useState(false)
  const [exited, setExited] = useState(false)
  const exit = useRef(0)
  const handleExited = useCallback(() => {
    window.clearTimeout(exit.current)
    exit.current = window.setTimeout(() => setExited(true), FOCUS_RETURN_MS)
  }, [])
  // Opened again before it was unmounted.
  useEffect(() => {
    if (open) window.clearTimeout(exit.current)
  }, [open])
  if (!open && failed) setFailed(false)
  if (open && exited) setExited(false)
  // Called off while its code still loaded: it never opened, so nothing would tell that it has closed.
  if (!open && wanted && (exited || !committed)) {
    setWanted(false)
    setCommitted(false)
  }
  if (open && !wanted && !failed) setWanted(true)
  if (!wanted) return null
  return (
    <LazyBoundary
      onError={() => {
        setFailed(true)
        setWanted(false)
        setCommitted(false)
        notifyLazyLoadFailed()
        onFailed?.()
      }}
    >
      <Suspense fallback={null}>
        {children(committed, handleExited)}
        <Committed onCommit={setCommitted} />
      </Suspense>
    </LazyBoundary>
  )
}

/**
 * For a window drawn only while it is wanted: `<LazyWindow>{wanted && <LazyRename opened onClose={close} />}</LazyWindow>`.
 * It opens and closes with its movement, and goes on showing what it did when it was last wanted. Escape also
 * calls it off before it shows, while its code is still loading, and leaves the window under it alone.
 */
export function LazyWindow({
  children,
  onClose,
}: {
  children: ReactElement<{ onClose?: () => void }> | false | null | undefined
  /** For a window that calls its own something else. */
  onClose?: () => void
}) {
  const open = Boolean(children)
  const last = useRef(children)
  if (children) last.current = children
  const [up, setUp] = useState(false)
  const latest = useRef({ onClose })
  latest.current.onClose = onClose ?? (last.current ? last.current.props.onClose : undefined)

  useEffect(() => {
    if (!open || up) return
    const entry = {}
    openWindows.push(entry)
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key !== 'Escape' || event.isComposing || openWindows[openWindows.length - 1] !== entry) return
      event.preventDefault()
      latest.current.onClose?.()
    }
    window.addEventListener('keydown', onKeyDown, { capture: true })
    return () => {
      window.removeEventListener('keydown', onKeyDown, { capture: true })
      openWindows.splice(openWindows.indexOf(entry), 1)
    }
  }, [open, up])

  return (
    <LazyOverlay
      open={open}
      onFailed={() => {
        forgetFailedLoads()
        latest.current.onClose?.()
      }}
    >
      {(committed, onExited) => (
        <Gated open={committed && open} onUp={setUp} onExited={onExited}>
          {last.current}
        </Gated>
      )}
    </LazyOverlay>
  )
}

function Gated({
  open,
  onUp,
  onExited,
  children,
}: {
  open: boolean
  onUp: (up: boolean) => void
  onExited: () => void
  children: ReactNode
}) {
  const shown = useRef(false)
  const gate = useMemo(
    () => ({
      open,
      onShown: () => {
        shown.current = true
        onUp(true)
      },
      onExited,
    }),
    [open, onUp, onExited],
  )
  useEffect(() => {
    if (!open) return
    return () => {
      // A window that never showed has no way out to tell of.
      if (!shown.current) onExited()
      shown.current = false
      onUp(false)
    }
  }, [open, onUp, onExited])
  return <WindowGate value={gate}>{children}</WindowGate>
}

function Committed({ onCommit }: { onCommit: (committed: boolean) => void }) {
  // In a task of its own: Mantine's Portal mounts its children from a layout effect, and an update
  // made in this commit's effects lands in that same render, so the overlay would still mount open.
  useEffect(() => {
    const id = setTimeout(() => onCommit(true), 0)
    return () => clearTimeout(id)
  }, [onCommit])
  return null
}
