import { Plural, Trans } from '@lingui/react/macro'
import { useRecycleBinRetention } from '../api/recycleBin'

/**
 * What happens to deleted files, as the note under the line of a confirm dialog that names them. Only
 * promises the recycle bin while it keeps files, and never once the server refused it (`refused`).
 * `one` when the line names a single file.
 */
export function BinNote({ refused, one }: { refused?: boolean; one?: boolean }) {
  const { data, isPending } = useRecycleBinRetention()

  if (refused || data?.days === 0) {
    return one ? <Trans>It is deleted for good.</Trans> : <Trans>They are deleted for good.</Trans>
  }
  if (data || isPending) {
    const days = data?.days ?? 14
    // Holds the line's place until the setting is in: a number shown before that could be wrong.
    return (
      <span style={data ? undefined : { visibility: 'hidden' }}>
        {one ? (
          <Plural
            value={days}
            one="It goes to the recycle bin for # day."
            other="It goes to the recycle bin for # days."
          />
        ) : (
          <Plural
            value={days}
            one="They go to the recycle bin for # day."
            other="They go to the recycle bin for # days."
          />
        )}
      </span>
    )
  }
  return one ? <Trans>It is deleted from disk.</Trans> : <Trans>They are deleted from disk.</Trans>
}
