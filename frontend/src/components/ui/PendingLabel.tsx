import type { ReactNode } from 'react'

export function PendingLabel({ pending, children }: { pending: ReactNode; children: ReactNode }) {
  return <span className="pending-label"><span className="pending-label-idle">{children}</span><span className="pending-label-busy">{pending}</span></span>
}
