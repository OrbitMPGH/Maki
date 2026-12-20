import { useMemo } from 'react'
import { msg } from '@lingui/core/macro'
import { useLingui } from '@lingui/react'
import type { MessageDescriptor } from '@lingui/core'

export type IncognitoMode = 'Off' | 'ScrobbleOnly' | 'Full'
const INCOGNITO_MODES: { value: IncognitoMode; label: MessageDescriptor }[] = [
  { value: 'Off', label: msg`Off` }, { value: 'ScrobbleOnly', label: msg`No scrobble` }, { value: 'Full', label: msg`Full` },
]

export function useIncognitoOptions(): { value: IncognitoMode; label: string }[] {
  const { _, i18n } = useLingui()
  return useMemo(() => INCOGNITO_MODES.map((o) => ({ ...o, label: _(o.label) })), [_, i18n.locale])
}
