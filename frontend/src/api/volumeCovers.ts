import { useMemo } from 'react'
import { useApiQuery } from './apiHelpers'

interface VolumeCovers {
  /** Volume number to the address of its cover. */
  covers: Record<string, string>
  /** Some volumes have no file of their own to show. */
  more: boolean
}

const HOUR = 60 * 60 * 1000

/**
 * The covers of an open shelf: at once those of volumes that are on disk as one file, then the rest, which
 * may wait for MangaBaka and MangaDex the first time.
 */
export function useVolumeCovers(seriesId: number): Record<string, string> | undefined {
  // A shelf without covers is a whole shelf, so nothing here is worth a message.
  const files = useApiQuery<VolumeCovers>(['volume-covers', seriesId], `/series/${seriesId}/volume-covers`, {
    staleTime: HOUR,
    retry: false,
    meta: { silent: true },
  })
  const sites = useApiQuery<VolumeCovers>(['volume-covers', seriesId, 'sites'], `/series/${seriesId}/volume-covers/sites`, {
    enabled: files.data?.more === true,
    staleTime: HOUR,
    retry: false,
    meta: { silent: true },
  })
  return useMemo(() => files.data && { ...sites.data?.covers, ...files.data.covers }, [files.data, sites.data])
}
