import type { MessageDescriptor } from '@lingui/core'
import { afterEach, beforeEach, expect, it } from 'vitest'
import { i18n } from '../i18n'
import { SETTINGS_ENTRIES, entryKeywords, entryVisible } from '../pages/settings/registry'
import { countSettings, findSettings, markSplit } from './settingsFind'

const everyone = SETTINGS_ENTRIES
const member = SETTINGS_ENTRIES.filter((e) => entryVisible(e, false, () => false))
const render = (m: MessageDescriptor) => i18n._(m)
const find = (query: string, visible = everyone) => findSettings(visible, query, render)
/** "card: inside, inside" */
const ids = (query: string, visible = everyone) =>
  find(query, visible).map((m) => [m.card.id, m.inside.map((e) => e.id).join(' ')].filter(Boolean).join(': '))

beforeEach(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))
afterEach(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))

it('shows a card for the settings inside it that match', () => {
  expect(ids('font')).toEqual(['accessibility: text-size readable-font'])
  expect(find('font')[0].whole).toBe(true)
})

it('finds "text" where a title or a search word has it', () => {
  // The mockup listed six. Naming, series cards and the rest of them have no such word in the registry.
  expect(ids('text')).toEqual(['accessibility: text-size text-spacing'])
  expect(countSettings(find('text'))).toBe(2)
})

it('finds a setting that no title names, and says by which word', () => {
  expect(ids('rtl')).toEqual(['reader'])
  expect(find('rtl')[0].by).toBe('rtl')
  expect(find('series page')[0].by).toBeUndefined()
})

it('puts a title that begins with it first, then one that has it, then the search words', () => {
  const ranks = find('source').map(({ card, inside }) => {
    const titles = [card, ...inside].map((e) => render(e.title).toLowerCase())
    return titles.some((x) => x.startsWith('source')) ? 0 : titles.some((x) => x.includes('source')) ? 1 : 2
  })
  expect(ranks).toEqual([...ranks].sort())
})

it('does not list a tab for its name alone, but takes the name beside another word', () => {
  const inLibrary = everyone.filter((e) => e.tab === 'library' && !e.within)
  const said = (e: (typeof everyone)[number]) => [render(e.title), ...entryKeywords(e, render)].join().toLowerCase()
  for (const { card, inside } of find('library')) expect([card, ...inside].some((e) => said(e).includes('library')), card.id).toBe(true)
  expect(find('library').filter((m) => m.card.tab === 'library').length).toBeLessThan(inLibrary.length)
  expect(ids('library naming')).toEqual(['naming'])
})

it('takes several words in any order, all of them, whatever their case and accents', () => {
  expect(ids('CHAPTERS   ahead')).toEqual(ids('ahead chapters'))
  expect(ids('Prépare áhead')).toContain('upscaling: prepare-ahead')
  expect(ids('ahead flaresolverr')).toEqual([])
})

it('has nothing for nothing and for a word no setting knows', () => {
  expect(find('')).toEqual([])
  expect(find('   ')).toEqual([])
  expect(find('zzzz')).toEqual([])
})

it('searches in the language on screen', () => {
  const german = { 'text-size': 'Schriftgröße', 'readable-font': 'Gut lesbare Schrift' }
  const words = everyone.filter((e) => e.within === 'accessibility' || e.id === 'accessibility').map((e) => [e.keywords.id, 'x'])
  const titles = Object.entries(german).map(([id, title]) => [everyone.find((e) => e.id === id)!.title.id, title])
  i18n.loadAndActivate({ locale: 'de', messages: Object.fromEntries([...words, ...titles]) })
  expect(ids('schrift')).toEqual(['accessibility: text-size readable-font'])
  expect(ids('SCHRIFTGROSSE')).toEqual(['accessibility: text-size'])
  expect(ids('readable font')).toEqual([])
})

it('never tells a member about a setting of the admins', () => {
  for (const entry of everyone.filter((e) => !member.includes(e))) {
    for (const words of [render(entry.title), ...entryKeywords(entry, render)]) {
      for (const { card, inside, by } of find(words, member)) {
        for (const shown of [card, ...inside]) expect(member, words).toContain(shown)
        if (by) expect([card, ...inside].some((e) => entryKeywords(e, render).includes(by)), words).toBe(true)
      }
    }
  }
})

it('marks what was typed, on the letters as they are written', () => {
  expect(markSplit('Readable font', 'font')).toEqual(['Readable ', 'font'])
  expect(markSplit('Größe', 'gros')).toEqual(['', 'Größ', 'e'])
  expect(markSplit('Series page', 'page series')).toEqual(['', 'Series', ' ', 'page'])
  expect(markSplit('Language', 'x')).toEqual(['Language'])
})
