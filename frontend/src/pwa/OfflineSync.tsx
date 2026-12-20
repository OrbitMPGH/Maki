import { useEffect, useRef } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { useAuth } from '../auth/AuthProvider'
import { useConnectivity } from '../lib/connectivity'
import { pwaSupported } from '../lib/pwa/serviceWorker'
import { loadOfflineChapters, requestOfflineMaintenance, resumeOfflineSaves } from './offlineChapters'
import { replayProgress, setQueueUser } from './progressQueue'

export function OfflineSync() {
  const { me } = useAuth()
  const connectivity = useConnectivity()
  const queryClient = useQueryClient()
  const userId = me?.id ?? null
  const maintainedFor = useRef<number | null>(null)
  useEffect(() => { setQueueUser(userId, queryClient); void loadOfflineChapters(userId); return () => { void loadOfflineChapters(null) } }, [userId, queryClient])
  useEffect(() => {
    if (userId === null || connectivity !== 'online' || !pwaSupported()) return
    void replayProgress()
    void resumeOfflineSaves()
    if (maintainedFor.current !== userId) { maintainedFor.current = userId; requestOfflineMaintenance() }
  }, [userId, connectivity])
  return null
}
