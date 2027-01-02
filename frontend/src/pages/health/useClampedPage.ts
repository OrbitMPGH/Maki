import { useEffect } from 'react'
import { PAGE_SIZE } from './shared'

/** Moves a pager back to its last page once that page empties, so a dismissed last row never strands it. */
export function useClampedPage(page: number, setPage: (page: number) => void, total: number | undefined) {
  useEffect(() => {
    if (total === undefined) return
    const last = Math.max(1, Math.ceil(total / PAGE_SIZE))
    if (page > last) setPage(last)
  }, [page, setPage, total])
}
