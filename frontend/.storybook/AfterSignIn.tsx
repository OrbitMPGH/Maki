import { useEffect, useState, type ReactNode } from 'react'
import { useAuth } from '../src/auth/AuthProvider'

export function AfterSignIn({ children }: { children: ReactNode }) {
  const { me } = useAuth()
  const [ready, setReady] = useState(false)
  useEffect(() => { if (me) setReady(true) }, [me])
  return ready ? children : null
}
