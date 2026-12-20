import { useMemo } from 'react'
import { msg } from '@lingui/core/macro'
import { useLingui } from '@lingui/react'
import type { MessageDescriptor } from '@lingui/core'

export type SeriesNotificationMode = 'Default' | 'All' | 'Reading' | 'Muted'
const SERIES_NOTIFICATION_MODES: { value: SeriesNotificationMode; label: MessageDescriptor }[] = [
  { value: 'Default', label: msg`Default` }, { value: 'All', label: msg`Every chapter` }, { value: 'Reading', label: msg`While reading` }, { value: 'Muted', label: msg`Muted` },
]
const SERIES_DEFAULT_MODES: { value: SeriesNotificationMode; label: MessageDescriptor }[] = [
  { value: 'All', label: msg`Every series` }, { value: 'Reading', label: msg`Only series I'm reading` },
]
const SERIES_NOTIFICATION_HELP: Record<SeriesNotificationMode, MessageDescriptor> = {
  Default: msg`Follows the default on your notification settings.`, All: msg`Tells you about every new chapter, whatever your default is.`,
  Reading: msg`Only while you're partway through the series and haven't marked it finished.`, Muted: msg`Nothing from this series. Admins still get download failures.`,
}
type Options = { value: SeriesNotificationMode; label: string }[]

export function useSeriesNotificationOptions(): Options {
  const { _, i18n } = useLingui()
  return useMemo(() => SERIES_NOTIFICATION_MODES.map((o) => ({ ...o, label: _(o.label) })), [_, i18n.locale])
}

export function useSeriesDefaultOptions(): Options {
  const { _, i18n } = useLingui()
  return useMemo(() => SERIES_DEFAULT_MODES.map((o) => ({ ...o, label: _(o.label) })), [_, i18n.locale])
}

export function useSeriesNotificationHelp(mode: SeriesNotificationMode): string { const { _ } = useLingui(); return _(SERIES_NOTIFICATION_HELP[mode]) }
