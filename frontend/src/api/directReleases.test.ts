import { i18n } from '@lingui/core'
import { beforeAll, describe, expect, it } from 'vitest'
import { confirmedChaptersText, releaseCoverageText, volumeCount, volumesText, type DirectReleaseDto } from './directReleases'

const volume = (volumeStart: number | null, volumeEnd = volumeStart, over: Partial<DirectReleaseDto> = {}) =>
  ({ volumeStart, volumeEnd, chapters: [], contents: 'confirmed', ...over }) as DirectReleaseDto

beforeAll(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))

describe('what a list of releases covers', () => {
  it.each([
    [[volume(2), volume(1), volume(3)], 'Vol. 1-3'],
    [[volume(1, 4), volume(3), volume(6)], 'Vol. 1-4, 6'],
    [[volume(1), volume(3), volume(5), volume(7), volume(8)], 'Vol. 1-8 with gaps'],
    [[volume(5), volume(null)], 'Vol. 5'],
    [[volume(null)], null],
  ])('names the volumes and the holes between them', (releases, text) => {
    expect(volumesText(releases)).toBe(text)
  })

  it('counts only chapters known to be the series own', () => {
    const chapters = (list: number[], contents: DirectReleaseDto['contents'] = 'confirmed') => volume(1, 1, { chapters: list, contents })
    expect(confirmedChaptersText([chapters([1, 2, 2.5, 3]), chapters([6, 7]), chapters([4, 5], 'ambiguous')])).toBe('Ch. 1-3, 6-7')
    expect(confirmedChaptersText([chapters([4, 5], 'ambiguous')])).toBeNull()
    expect(releaseCoverageText(chapters([1, 2, 5]))).toBe('Vol. 1 · Ch. 1-2, 5')
  })

  it('does not hide a missing chapter behind parts of others', () => {
    const chapters = (list: number[]) => confirmedChaptersText([volume(1, 1, { chapters: list })])
    expect(chapters([1, 1.5, 2.5])).toBe('Ch. 1-1.5, 2.5')
    expect(chapters([0.5, 1, 1.5, 2])).toBe('Ch. 0.5-2')
  })

  it('counts a volume once however many uploads there are', () => {
    expect(volumeCount([volume(1), volume(1), volume(3, 5), volume(4), volume(null)])).toBe(4)
  })
})
