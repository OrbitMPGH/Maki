import { useEffect, useMemo } from 'react'
import { useLingui } from '@lingui/react'
import { useMe } from '../../api/auth'
import { ensureCatalogGroup } from '../../i18n'
import type { GlossaryOptions } from './match'

const NATIVE_LOCALES = new Set(['ja', 'ko', 'zh-Hans'])

export function useGlossaryOptions(): GlossaryOptions | null {
  const { i18n } = useLingui()
  const { data: me } = useMe()
  const rating = me?.maxContentRating
  const allowExplicit = rating === 'erotica' || rating === 'pornographic'
  const on = !NATIVE_LOCALES.has(i18n.locale)
  useEffect(() => { if (on) void ensureCatalogGroup('glossary').catch(() => {}) }, [on, i18n.locale])
  return useMemo(() => (on ? { allowExplicit } : null), [on, allowExplicit])
}
