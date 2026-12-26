import { useMemo } from 'react'
import { useLabel } from '../../i18n-context'
import { useSourceLabel } from '../../sourceLabels'
import type { NeedsYouWords } from './describe'

/** What `describeNeedsYou` needs from the page. Changes with the language, so the words are made anew. */
export function useNeedsYouWords(): NeedsYouWords {
  const render = useLabel()
  const source = useSourceLabel()
  return useMemo(() => ({ render, source }), [render, source])
}
