import { Component, Suspense, useCallback, useEffect, useState, type ReactNode } from 'react'
import { t as now } from '@lingui/core/macro'
import { errToast } from '../lib/toast'

export class LazyBoundary extends Component<{ children: ReactNode; onError: () => void }, { failed: boolean }> {
  state = { failed: false }
  static getDerivedStateFromError() { return { failed: true } }
  componentDidCatch(error: unknown) { console.error('Lazy component failed to load', error); this.props.onError() }
  render() { return this.state.failed ? null : this.props.children }
}

export function LazyOverlay({ open, onFailed, children }:  { open: boolean; onFailed?: () => void; children: (committed: boolean, onExited: () => void) => ReactNode }) {
  const [wanted, setWanted] = useState(false)
  const [committed, setCommitted] = useState(false)
  const [failed, setFailed] = useState(false)
  const [exited, setExited] = useState(false)
  const handleExited = useCallback(() => setExited(true), [])
  if (!open && failed) setFailed(false)
  if (open && exited) setExited(false)
  if (!open && exited && wanted) { setWanted(false); setCommitted(false) }
  if (open && !wanted && !failed) setWanted(true)
  if (!wanted) return null
  return (
    <LazyBoundary
      onError={() => {
        setFailed(true)
        setWanted(false)
        setCommitted(false)
        errToast(now`This part of Maki didn't load. Check the connection and open it again.`)
        onFailed?.()
      }}
    >
      <Suspense fallback={null}> {children(committed, handleExited)} <Committed onCommit={setCommitted} /> </Suspense>
    </LazyBoundary>
  )
}

function Committed({ onCommit }: { onCommit: (committed: boolean) => void }) {
  useEffect(() => { const id = setTimeout(() => onCommit(true), 0); return () => clearTimeout(id) }, [onCommit])
  return null
}
