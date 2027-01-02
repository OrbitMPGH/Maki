import { useCallback } from 'react'
import { useConnectivity } from '../lib/connectivity'
import { useOfflineChapters } from './offlineChapters'

/** Whether a chapter can be opened now: offline, only one saved on this device. */
export function useOpenable(): (chapterId: number) => boolean {
  const offline = useConnectivity() === 'offline'
  const { records } = useOfflineChapters()
  return useCallback(
    (chapterId: number) => {
      if (!offline) return true
      const saved = records.get(chapterId)?.state
      return saved === 'saved' || saved === 'stale'
    },
    [offline, records],
  )
}
