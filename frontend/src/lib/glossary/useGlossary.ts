import { useEffect, useMemo } from 'react'
import { useLingui } from '@lingui/react'
import { useMe } from '../../api/auth'
import { ensureCatalogGroup } from '../../i18n'
import type { GlossaryOptions } from './match'

/** Readers of these interface languages already know the words, so nothing is explained. */
const NATIVE_LOCALES = new Set(['ja', 'ko', 'zh-Hans'])

/**
 * Null in a Japanese, Korean or Chinese interface, where nothing is explained. There is no switch:
 * the underline is quiet and nothing opens until a word is hovered, tapped or focused.
 */
export function useGlossaryOptions(): GlossaryOptions | null {
  const { i18n } = useLingui()
  const { data: me } = useMe()
  const rating = me?.maxContentRating
  const allowExplicit = rating === 'erotica' || rating === 'pornographic'
  const on = !NATIVE_LOCALES.has(i18n.locale)
  useEffect(() => {
    if (on) void ensureCatalogGroup('glossary').catch(() => {})
  }, [on, i18n.locale])
  return useMemo(() => (on ? { allowExplicit } : null), [on, allowExplicit])
}
