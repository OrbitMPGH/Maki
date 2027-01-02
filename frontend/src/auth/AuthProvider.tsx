import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { getInitialize, initializeNow, isOfflineUnavailable, isServerUnreachable, checkSession, setAccountHandler, setUnauthorizedHandler } from '../api/client'
import { dropAccountData, ME_QUERY_KEY, setSetupDoneHandler, useMe, type Me, type Permission } from '../api/auth'
import { ACCOUNT_KEYS, noteSignedInUser } from '../lib/pageState'
import { clearQueueUser } from '../pwa/progressQueue'
import { clearBootRecords } from '../lib/pwa/serviceWorker'

interface AuthState {
  me: Me | null
  loading: boolean
  /** True while the placeholder account from the multi-user migration is unclaimed. */
  setupNeeded: boolean
  /** Admin satisfies every permission, since the server already expands it into `permissionNames`. */
  can: (permission: Permission) => boolean
  /** One enabled account and the mode left on: hide what only makes sense with several people. */
  singleUser: boolean
  /** Signed-in state unknown: the server is unreachable and this device holds no copy of it. */
  offline: boolean
  /** Asks the server who is signed in again, for the offline screen. Settles once it has answered. */
  retry: () => Promise<void>
}

const AuthContext = createContext<AuthState | null>(null)

export function AuthProvider({ children }: { children: ReactNode }) {
  const qc = useQueryClient()
  // If preloaded bootstrap already populated ME_QUERY_KEY or /initialize.json already resolved,
  // setup status is known synchronously without waiting a render cycle.
  const [setupNeeded, setSetupNeeded] = useState<boolean | null>(() =>
    qc.getQueryData<Me | null>(ME_QUERY_KEY) ? false : (initializeNow()?.setupNeeded ?? null),
  )

  // An unreachable bootstrap is treated as "setup done" so the identity check runs, and marked so the
  // gate shows the offline screen, whose retry asks for the bootstrap again.
  const [bootFailed, setBootFailed] = useState(false)
  const askInitialize = useCallback(
    (live: () => boolean = () => true) =>
      getInitialize().then(
        (init) => {
          if (!live()) return init.setupNeeded
          setBootFailed(false)
          setSetupNeeded(init.setupNeeded)
          return init.setupNeeded
        },
        () => {
          if (live()) {
            setBootFailed(true)
            setSetupNeeded((known) => known ?? false)
          }
          return null
        },
      ),
    [],
  )
  useEffect(() => {
    let cancelled = false
    void askInitialize(() => !cancelled)
    return () => {
      cancelled = true
    }
  }, [askInitialize])

  // Don't ask who the user is until we know an account even exists; during first-run setup /auth/me
  // is guaranteed to 401 and would only produce a spurious redirect.
  // Only a 401 signs anybody out (the unauthorized handler below). A server that cannot be reached
  // leaves whatever identity is cached, and with none cached the gate shows the offline screen
  // rather than a login form that could only fail.
  const { data: me, isLoading, isFetched, error, refetch } = useMe(setupNeeded === false)
  const offline = !me && (isOfflineUnavailable(error) || bootFailed || isServerUnreachable(error))
  const isAdmin = me?.permissionNames.includes('Admin') ?? false
  const prevHealthScope = useRef<{ id: number | undefined; isAdmin: boolean } | null>(null)
  useEffect(() => {
    const prev = prevHealthScope.current
    prevHealthScope.current = { id: me?.id, isAdmin }
    // Not when the account first becomes known: nothing of anybody else is cached then, and what asks at once
    // is already waiting for its answer.
    if (prev?.id !== undefined && (prev.id !== me?.id || prev.isAdmin !== isAdmin)) {
      // Reset, not removed: the top bar asks all the time, and would never hear again of a removed query.
      void qc.resetQueries({ queryKey: ['needs-you'] })
      qc.removeQueries({ queryKey: ['health-workspace'] })
    }
  }, [qc, me?.id, isAdmin])

  useEffect(() => {
    // Any 401 from anywhere drops the cached identity, which re-renders the guard below into the
    // login screen. Registered here so the ~150 query hooks need no 401 handling of their own.
    // An expired session takes the rest of the cache with it, or the next account to sign in on
    // this tab would see the previous one's data until each query refetched.
    setUnauthorizedHandler(() => {
      clearBootRecords()
      clearQueueUser()
      dropAccountData(qc)
      qc.setQueryData(ME_QUERY_KEY, null)
    })
    return () => setUnauthorizedHandler(null)
  }, [qc])

  // Signed out, or in as somebody else, in another tab: this one would go on showing the old account and act as
  // the new one.
  useEffect(() => {
    const known = () => qc.getQueryData<Me | null>(ME_QUERY_KEY)
    setAccountHandler((me) => {
      if (!known() || known()!.id === me.id) return
      clearBootRecords()
      noteSignedInUser(me.id)
      dropAccountData(qc)
      qc.setQueryData(ME_QUERY_KEY, me)
    })
    const onStorage = (event: StorageEvent) => {
      if (ACCOUNT_KEYS.includes(event.key) && known()) checkSession()
    }
    window.addEventListener('storage', onStorage)
    return () => {
      setAccountHandler(null)
      window.removeEventListener('storage', onStorage)
    }
  }, [qc])

  useEffect(() => {
    setSetupDoneHandler(() => setSetupNeeded(false))
    return () => setSetupDoneHandler(null)
  }, [])

  const value = useMemo<AuthState>(
    () => ({
      me: me ?? null,
      loading: setupNeeded === null || (setupNeeded === false && isLoading && !isFetched),
      setupNeeded: setupNeeded === true,
      can: (permission) => me?.permissionNames.includes(permission) ?? false,
      singleUser: me?.singleUser ?? false,
      offline,
      retry: async () => {
        if (bootFailed && (await askInitialize()) !== false) return
        await refetch()
      },
    }),
    [me, isLoading, isFetched, setupNeeded, offline, refetch, bootFailed, askInitialize],
  )

  return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>
}

export function useAuth(): AuthState {
  const context = useContext(AuthContext)
  if (!context) throw new Error('useAuth must be used inside AuthProvider')
  return context
}
