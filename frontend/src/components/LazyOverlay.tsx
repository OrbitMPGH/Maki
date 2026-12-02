import { Suspense, useEffect, useState, type ReactNode } from 'react'

/**
 * Mounts a lazily loaded overlay on its first open and keeps it mounted, so its close transition
 * runs. `children` gets `committed`, false on the overlay's first commit: a Mantine modal that
 * mounts already open skips its enter transition, so the caller holds it closed until then.
 */
export function LazyOverlay({ open, children }: { open: boolean; children: (committed: boolean) => ReactNode }) {
  const [wanted, setWanted] = useState(false)
  const [committed, setCommitted] = useState(false)
  if (open && !wanted) setWanted(true)
  if (!wanted) return null
  return (
    <Suspense fallback={null}>
      {children(committed)}
      <Committed onCommit={setCommitted} />
    </Suspense>
  )
}

function Committed({ onCommit }: { onCommit: (committed: boolean) => void }) {
  useEffect(() => onCommit(true), [onCommit])
  return null
}
