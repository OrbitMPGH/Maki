import type { ReactNode } from 'react'
import { useLocation } from 'react-router-dom'

/** A page long enough to scroll, for what stands at the bottom of the shell. It says where the app is. */
export function LongPage({ children }: { children?: ReactNode }) {
  const { pathname, search } = useLocation()
  return (
    <>
      <main id="main" className="mantine-AppShell-main" tabIndex={-1} style={{ padding: 16 }}>
        <output aria-label="Address">{pathname + search}</output>
        <div style={{ height: 3000 }} />
      </main>
      {children}
    </>
  )
}
