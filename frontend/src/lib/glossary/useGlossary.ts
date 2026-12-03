import { useMemo } from 'react'
import { useLocalStorage } from '@mantine/hooks'
import { useLingui } from '@lingui/react'
import { useMe } from '../../api/auth'
import type { GlossaryOptions } from './match'

/** Readers of these interface languages already know the words, so nothing is explained. */
const NATIVE_LOCALES = new Set(['ja', 'ko', 'zh-Hans'])

export function glossaryAvailable(locale: string): boolean {
  return !NATIVE_LOCALES.has(locale)
}

export function useGlossaryEnabled() {
  return useLocalStorage({
    key: 'maki-glossary',
    defaultValue: true,
    getInitialValueInEffect: false,
    deserialize: (value) => value !== 'false',
  })
}

/** Null when nothing should be explained: switched off, or a Japanese, Korean or Chinese interface. */
export function useGlossaryOptions(): GlossaryOptions | null {
  const { i18n } = useLingui()
  const [enabled] = useGlossaryEnabled()
  const { data: me } = useMe()
  const rating = me?.maxContentRating
  const allowExplicit = rating === 'erotica' || rating === 'pornographic'
  const on = enabled && glossaryAvailable(i18n.locale)
  return useMemo(() => (on ? { allowExplicit } : null), [on, allowExplicit])
}
