import { useLingui } from '@lingui/react/macro'
import type { NoteDto } from '../../api/notes'

export function useAuthorLabel() {
  const { t } = useLingui()
  return (note: NoteDto) => {
    if (note.isMine) return t`You`
    if (note.author === null) return t`Deleted account`
    return note.author.name ?? t`Another reader`
  }
}
