import type { MessageDescriptor } from '@lingui/core'
import { ratingWordFor } from '../../lib/ratingWords'
import { formatRating, parseRating, shownRating, type RatingPrecision } from '../../lib/rating'
import { prepareQuery, prepareTitle } from '../../lib/fuzzySearch'
import type { SeriesDto } from '../../api/types'
import type { BackgroundOption } from '../../theme-context'
import { nameFit } from './rank'
import type { Row } from './rows'

const SCORES = [10, 9, 8, 7, 6, 5, 4, 3, 2, 1]

/** The ten whole scores, and one in between when it is typed and the precision has it. */
export function rateRows(
  series: SeriesDto,
  typed: string,
  precision: RatingPrecision,
  render: (word: MessageDescriptor) => string,
  rate: (value: number) => void,
): Row[] {
  const now = shownRating(series)
  const text = typed.trim()
  const exact = precision === 'decimal' ? parseRating(text) : null
  const scores = exact !== null && !Number.isInteger(exact) ? [exact] : SCORES
  const query = prepareQuery(text)
  return scores
    .map((value) => ({ value, score: formatRating(value, precision), word: render(ratingWordFor(value).label) }))
    .filter(
      ({ value, score, word }) =>
        !text || value === exact || score.startsWith(text) || (Number.isNaN(Number(text)) && nameFit(query, prepareTitle(word)) !== null),
    )
    // "1" is meant as a 1 before it is the start of a 10.
    .sort((a, b) => Number(b.score === text || b.value === exact) - Number(a.score === text || a.value === exact))
    .map(({ value, score, word }) => ({
      look: 'score',
      key: `score-${value}`,
      section: null,
      score,
      word,
      now: now !== null && formatRating(now, precision) === score,
      parts: [{ id: 'do', label: `${score}, ${word}`, does: 'do', press: { act: () => rate(value) } }],
    }))
}

export function backgroundRows(
  options: readonly BackgroundOption[],
  before: string,
  typed: string,
  render: (word: MessageDescriptor) => string,
  choose: (id: string) => void,
): Row[] {
  const query = prepareQuery(typed)
  return options
    .map((option) => ({ option, name: render(option.label) }))
    .filter(({ name }) => !typed.trim() || nameFit(query, prepareTitle(name)) !== null)
    .map(({ option, name }) => ({
      look: 'ground',
      key: `ground-${option.id}`,
      section: null,
      option,
      now: option.id === before,
      parts: [{ id: 'do', label: name, does: 'do', press: { act: () => choose(option.id) } }],
    }))
}
