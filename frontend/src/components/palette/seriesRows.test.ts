import { describe, expect, it } from 'vitest'
import type { SeriesDto } from '../../api/types'
import { otherTitle } from './seriesRows'

const series = (displayTitle: string, ...altTitleNames: string[]) =>
  ({ title: displayTitle, displayTitle, originalTitle: null, altTitleNames }) as unknown as SeriesDto

describe('otherTitle', () => {
  const ogami = series("Ogami-san Can't Keep It In", 'Oogami-san, Dadamore desu.', 'Ogami Returns')

  it('is the one that fits best, not the first with the letters in it', () => {
    expect(otherTitle(ogami, 're')).toBe('Ogami Returns')
    expect(otherTitle(ogami, 'dada')).toBe('Oogami-san, Dadamore desu.')
  })

  it('is nothing while the shown title matches', () => {
    expect(otherTitle(ogami, 'keep')).toBeNull()
    expect(otherTitle(ogami, 'kep')).toBeNull()
  })

  it('says which title a typo was matched with', () => {
    expect(otherTitle(ogami, 'dadamoer')).toBe('Oogami-san, Dadamore desu.')
    expect(otherTitle(ogami, 'ogamy-san')).toBeNull()
  })
})
