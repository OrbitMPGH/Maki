import { i18n } from '@lingui/core'

export function railSubtitle(rail: { subtitle?: string | null; subtitleTitles?: string[] | null }): string | null {
  const text = rail.subtitle ?? null
  const titles = rail.subtitleTitles
  if (text === null || !titles || titles.length === 0) return text
  const joined = typeof Intl.ListFormat === 'function' ? new Intl.ListFormat(i18n.locale || undefined).format(titles) : titles.join(', ')
  return text.replace(/\{(?:list|titles)\}/, () => joined)
}
