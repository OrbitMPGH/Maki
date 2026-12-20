import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { SelectCards, type SelectCardOption } from './SelectCards'
import { CONTENT_RATING_LABELS, type ContentRating } from '../api/hooks'
import { useLabel } from '../i18n-context'

export const CONTENT_RATINGS: ContentRating[] = ['safe', 'suggestive', 'erotica', 'pornographic']
const SUBTITLES: Record<ContentRating, MessageDescriptor> = {
  safe: msg`Only safe titles`, suggestive: msg`+ suggestive titles`, erotica: msg`+ erotica (default)`, pornographic: msg`Everything, no filter`,
}

export function ContentRatingCards({ value, onChange, disabled }:  { value: ContentRating; onChange: (rating: ContentRating) => void; disabled?: boolean }) {
  const label = useLabel()
  const options: SelectCardOption<ContentRating>[] = CONTENT_RATINGS.map((rating) => ({ value: rating, title: label(CONTENT_RATING_LABELS[rating]), subtitle: label(SUBTITLES[rating]) }))
  return <SelectCards options={options} value={value} onChange={onChange} fillLeft={true} disabled={disabled} />
}
