import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'

vi.mock('@locales/en/client.po', () => ({ messages: { core: 'Core' } }))
vi.mock('@locales/de/client.po', () => ({ messages: { core: 'Kern' } }))
vi.mock('@locales/en/client.po?slice=stats', () => ({ messages: { stats: 'Stats' } }))
vi.mock('@locales/en/client.po?slice=glossary', () => ({ messages: { glossary: 'Glossary' } }))
vi.mock('@locales/de/client.po?slice=stats', () => ({ messages: { stats: 'Statistik' } }))
vi.mock('@locales/de/client.po?slice=glossary', () => ({ messages: { glossary: 'Glossar' } }))

const { ensureCatalogGroup, i18n, loadLocale } = await import('./i18n')
// Not i18n._('…') in the tests: the extractor would take these ids for texts of the app.
const text = (id: string) => i18n._(id)

describe('catalogue slices', () => {
  let stop = () => {}
  const countChanges = () => {
    const change = vi.fn()
    stop = i18n.on('change', change)
    return change
  }
  beforeAll(() => loadLocale('en'))
  afterEach(() => stop())

  it('adds a slice nothing asked for without re-rendering the app', async () => {
    const change = countChanges()
    await ensureCatalogGroup('stats')
    expect(text('stats')).toBe('Stats')
    expect(change).not.toHaveBeenCalled()
  })

  it('re-renders once when the slice brings text that was already asked for', async () => {
    expect(text('glossary')).toBe('glossary')
    const change = countChanges()
    await Promise.all([ensureCatalogGroup('glossary'), ensureCatalogGroup('glossary')])
    expect(change).toHaveBeenCalledOnce()
    expect(text('glossary')).toBe('Glossary')
  })

  it('brings the opened slices along on a language switch, re-rendering what showed their ids', async () => {
    await Promise.all([ensureCatalogGroup('stats'), ensureCatalogGroup('glossary')])
    const seen: string[] = []
    stop = i18n.on('change', () => seen.push(text('stats')))
    await loadLocale('de')
    expect(seen.at(-1)).toBe('Statistik')
    expect(text('glossary')).toBe('Glossar')
    expect(text('core')).toBe('Kern')
  })
})
