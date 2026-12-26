import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'
import { useLocation, useNavigate } from 'react-router-dom'

/** After the last letter, before the results change. */
const SETTLE_MS = 120
/** After the results changed, before the address does. */
const ADDRESS_MS = 180

export interface FindState {
  /** What stands in the field. */
  typed: string
  /** What the results are for. Empty while only cards that aren't saved yet keep Find open. */
  query: string
  /** The results stand in place of the tab. */
  open: boolean
  /** The tab holds unsaved edits, so it stays, and the results wait. */
  held: boolean
  type: (value: string) => void
  /** Empties the field and brings the tab back. The address follows once the results are gone, with whatever wasn't saved in them. */
  close: () => void
}

/**
 * What is being looked for in Settings, kept in the address as `find`. `place` is the tab under it, `linked`
 * that the address names a setting to go to, and `unsaved` that a card on screen holds unsaved edits: on
 * the tab they keep the results from replacing it, in the results they keep those open.
 */
export function useFind({ place, linked, unsaved }: { place: string; linked: boolean; unsaved: boolean }): FindState {
  const location = useLocation()
  const navigate = useNavigate()
  const inAddress = new URLSearchParams(location.search).get('find')?.trim() ?? ''
  const [typed, setTyped] = useState(inAddress)
  const [query, setQuery] = useState(inAddress)
  const [open, setOpen] = useState(inAddress !== '')
  const written = useRef(inAddress)

  // Another address came: a link to a setting, another tab, Back or Forward.
  const under = useRef(place)
  useLayoutEffect(() => {
    const moved = under.current !== place
    under.current = place
    if (inAddress === written.current && !moved && !linked) return
    const next = linked ? '' : inAddress
    written.current = inAddress
    setTyped(next)
    setQuery(next)
    setOpen(next !== '')
  }, [inAddress, place, linked])

  useEffect(() => {
    const next = typed.trim()
    if (next === query) return
    const timer = window.setTimeout(() => setQuery(next), SETTLE_MS)
    return () => window.clearTimeout(timer)
  }, [typed, query])

  if (!open && query && !unsaved) setOpen(true)
  if (open && !query && !unsaved) setOpen(false)

  const latest = useRef(location)
  latest.current = location
  const write = useCallback(
    (value: string) => {
      if (value === written.current) return
      written.current = value
      const params = new URLSearchParams(latest.current.search)
      if (value) params.set('find', value)
      else params.delete('find')
      navigate({ search: params.toString() }, { replace: true, state: latest.current.state })
    },
    [navigate],
  )
  useEffect(() => {
    if (open && !query) return
    const timer = window.setTimeout(() => write(open ? query : ''), ADDRESS_MS)
    return () => window.clearTimeout(timer)
  }, [open, query, write])

  const close = useCallback(() => {
    setTyped('')
    setQuery('')
    setOpen(false)
  }, [])

  return { typed, query, open, held: !open && query !== '', type: setTyped, close }
}
