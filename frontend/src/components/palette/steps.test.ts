import { i18n } from '@lingui/core'
import { beforeAll, expect, it } from 'vitest'
import type { SeriesDto } from '../../api/types'
import type { RatingPrecision } from '../../lib/rating'
import { rateRows } from './steps'

beforeAll(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))

const scores = (typed: string, precision: RatingPrecision) =>
  rateRows({ rating: 10 } as SeriesDto, typed, precision, (word) => i18n._(word), () => {}).map((row) => row.look === 'score' && row.score)

it('puts the score that was typed before the ones that start with it', () => {
  expect(scores('1', 'whole')).toEqual(['1', '10'])
  expect(scores('1', 'decimal')).toEqual(['1.0', '10.0'])
  expect(scores('10', 'whole')).toEqual(['10'])
  expect(scores('7.5', 'decimal')).toEqual(['7.5'])
  expect(scores('', 'whole')[0]).toBe('10')
})
