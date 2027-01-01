import { useEffect, useRef, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import type { SeriesRequest, useSeriesRequests } from '../../api/requests'
import { DUR } from '../../lib/motion'

/**
 * The request a notification leads to (`/requests?request=12`). `lead` is called once with it, as soon as
 * it is in the list, and the address is cleaned. Returns its id for as long as its row should be tinted.
 */
export function useLinkedRequest(
  { data: requests, isFetching, refetch }: ReturnType<typeof useSeriesRequests>,
  lead: (request: SeriesRequest) => void,
): number | null {
  const [params, setParams] = useSearchParams()
  const asked = Number(params.get('request')) || null
  const [pointed, setPointed] = useState<number | null>(null)
  const refetchedFor = useRef<number | null>(null)

  useEffect(() => {
    if (asked === null || !requests) return
    const found = requests.find((r) => r.id === asked)
    if (!found) {
      // The list in memory can be older than the notification.
      if (isFetching) return
      if (refetchedFor.current !== asked) {
        refetchedFor.current = asked
        void refetch()
        return
      }
    }
    setParams(
      (current) => {
        const next = new URLSearchParams(current)
        next.delete('request')
        return next
      },
      { replace: true },
    )
    if (found) {
      setPointed(found.id)
      lead(found)
    }
    // Only a new address or a new list leads anywhere.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [asked, requests, isFetching])

  useEffect(() => {
    if (pointed === null) return
    const timer = setTimeout(() => setPointed(null), DUR.highlight * 1000)
    return () => clearTimeout(timer)
  }, [pointed])

  return pointed
}
