import { beforeAll, expect, it } from 'vitest'
import type { SeriesFileDto } from '../api/types'
import { i18n } from '../i18n'
import { parsedElsewhere } from './SeriesFilesSection'

beforeAll(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))

const file = (parsedLabel: string | null, mappedChapters: string[], isVolume = false) =>
  ({ parsedLabel, mappedChapters, isVolume, status: 'linked' }) as unknown as SeriesFileDto

it('stays quiet when the name and the link agree', () => {
  expect(parsedElsewhere(file('Ch.5', ['5']))).toBeNull()
  expect(parsedElsewhere(file('Vol.3', [], true))).toBeNull()
  expect(parsedElsewhere(file(null, ['5']))).toBeNull()
})

it('says what the name reads as when the file is linked to another chapter', () => {
  expect(parsedElsewhere(file('Ch.5', ['6']))).toBe('Ch. 5')
})
