import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'

vi.mock('@locales/en/client.po', () => ({ messages: { core: 'Core' } }))
vi.mock('@locales/de/client.po', () => ({ messages: { core: 'Kern' } }))
vi.mock('@locales/en/client.po?slice=stats', () => ({ messages: { stats: 'Stats' } }))
vi.mock('@locales/en/client.po?slice=glossary', () => ({ messages: { glossary: 'Glossary' } }))
vi.mock('@locales/de/client.po?slice=stats', () => ({ messages: { stats: 'Statistik' } }))
vi.mock('@locales/de/client.po?slice=glossary', () => ({ messages: { glossary: 'Glossar' } }))

const { ensureCatalogGroup, i18n, loadLocale } = await import('./i18n')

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
    expect(i18n._('stats')).toBe('Stats')
    expect(change).not.toHaveBeenCalled()
  })

  it('re-renders once when the slice brings text that was already asked for', async () => {
    expect(i18n._('glossary')).toBe('glossary')
    const change = countChanges()
    await Promise.all([ensureCatalogGroup('glossary'), ensureCatalogGroup('glossary')])
    expect(change).toHaveBeenCalledOnce()
    expect(i18n._('glossary')).toBe('Glossary')
  })

  it('brings the opened slices along on a language switch, re-rendering what showed their ids', async () => {
    const seen: string[] = []
    stop = i18n.on('change', () => seen.push(i18n._('stats')))
    await loadLocale('de')
    expect(seen.at(-1)).toBe('Statistik')
    expect(i18n._('glossary')).toBe('Glossar')
    expect(i18n._('core')).toBe('Kern')
  })
})
