import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { getInitialize, initializeNow, isOfflineUnavailable, isServerUnreachable, setUnauthorizedHandler } from '../api/client'
import { dropAccountData, ME_QUERY_KEY, setSetupDoneHandler, useMe, type Me, type Permission } from '../api/auth'
import { clearQueueUser } from '../pwa/progressQueue'

interface AuthState {
  me: Me | null; loading: boolean; setupNeeded: boolean; can: (permission: Permission) => boolean; singleUser: boolean; offline: boolean;
  retry: () => Promise<void>;
}
const AuthContext = createContext<AuthState | null>(null)

export function AuthProvider({ children }: { children: ReactNode }) {
  const qc = useQueryClient()
  const [setupNeeded, setSetupNeeded] = useState<boolean | null>(() => qc.getQueryData<Me | null>(ME_QUERY_KEY) ? false : (initializeNow()?.setupNeeded ?? null))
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
          if (live()) { setBootFailed(true); setSetupNeeded((known) => known ?? false) }
          return null
        },
      ),
    [],
  )
  useEffect(() => { let cancelled = false; void askInitialize(() => !cancelled); return () => { cancelled = true } }, [askInitialize])
  const { data: me, isLoading, isFetched, error, refetch } = useMe(setupNeeded === false)
  const offline = !me && (isOfflineUnavailable(error) || bootFailed || isServerUnreachable(error))
  const isAdmin = me?.permissionNames.includes('Admin') ?? false
  const prevHealthScope = useRef<{ id: number | undefined; isAdmin: boolean } | null>(null)
  useEffect(() => {
    const prev = prevHealthScope.current
    prevHealthScope.current = { id: me?.id, isAdmin }
    if (prev !== null && (prev.id !== me?.id || prev.isAdmin !== isAdmin)) { qc.removeQueries({ queryKey: ['health'] }); qc.removeQueries({ queryKey: ['health-workspace'] }) }
  }, [qc, me?.id, isAdmin])
  useEffect(() => {
    setUnauthorizedHandler(() => { clearQueueUser(); dropAccountData(qc); qc.setQueryData(ME_QUERY_KEY, null) })
    return () => setUnauthorizedHandler(null)
  }, [qc])
  useEffect(() => { setSetupDoneHandler(() => setSetupNeeded(false)); return () => setSetupDoneHandler(null) }, [])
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
