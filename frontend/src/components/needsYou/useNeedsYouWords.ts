import { useMemo } from 'react'
import { useAuth } from '../../auth/AuthProvider'
import { useLabel } from '../../i18n-context'
import { useSourceLabel } from '../../sourceLabels'
import type { NeedsYouWords } from './describe'

/** What `describeNeedsYou` needs from the page. Changes with the language, so the words are made anew. */
export function useNeedsYouWords(): NeedsYouWords {
  const render = useLabel()
  const source = useSourceLabel()
  const admin = useAuth().can('Admin')
  return useMemo(() => ({ render, source, admin }), [render, source, admin])
}
