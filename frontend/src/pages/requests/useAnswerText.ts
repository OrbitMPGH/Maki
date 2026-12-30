import { plural } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import { needsFolder, type Answer } from './decide'

/** What a card said last: the line in its place, and what a screen reader hears. */
export function useAnswerText() {
  const { t } = useLingui()
  return ({ request, kind, result, there }: Answer): string => {
    if (kind === 'no') return t`You said no`
    if (kind === 'later') return t`Kept for later`
    if (kind === 'taken') return t`Somebody else was first`
    const queued = result?.queuedCount ?? 0
    if (there) return t`It was in the library already`
    if (!needsFolder(request)) {
      return queued > 0
        ? plural(queued, { one: '# chapter is downloading', other: '# chapters are downloading' })
        : t`Approved, nothing to download`
    }
    return queued > 0
      ? plural(queued, { one: 'Added, # chapter is downloading', other: 'Added, # chapters are downloading' })
      : t`Added, nothing is downloading yet`
  }
}
