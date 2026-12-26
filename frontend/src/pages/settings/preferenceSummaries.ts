import { t } from '@lingui/core/macro'
import { formatList, formatNumber, formatPercent } from '../../format'
import type { A11yPrefs } from '../../lib/a11yPrefs'

/** What the closed rows of Preferences say. They read the active language, so call them while rendering. */

export function motionSummary({
  asked,
  reduced,
  transitions,
  covers,
}: {
  /** The device asks for it and nobody chose here. */
  asked: boolean
  reduced: boolean
  transitions: boolean
  covers: boolean
}) {
  if (reduced) return asked ? t`Your device asks for less` : t`Reduced`
  return transitions && covers ? t`Full` : t`Partly off`
}

export function seriesPageSummary({ related, similar, fullWidth }: { related: boolean; similar: boolean; fullWidth: boolean }) {
  const parts = [related && t`Related series`, similar && t`More like this`].filter((part) => part !== false)
  const sections = parts.length > 0 ? formatList(parts) : t`Neither shown`
  return fullWidth ? t`${sections}, full width` : sections
}

export function textSummary({ textScale, readableFont, wideSpacing }: A11yPrefs) {
  const size = formatPercent(textScale / 100)
  return formatList([size, readableFont && t`readable font`, wideSpacing && t`wider spacing`].filter((part) => part !== false))
}

export function contrastSummary({ contrast, palette, transparency }: A11yPrefs) {
  const parts = [
    contrast === 'on' && t`High contrast`,
    contrast === 'off' && t`High contrast off`,
    palette === 'redgreen' && t`Red-green palette`,
    palette === 'blueyellow' && t`Blue-yellow palette`,
    transparency === 'reduce' && t`Less transparency`,
  ].filter((part) => part !== false)
  return parts.length > 0 ? formatList(parts) : t`Match system`
}

export function controlsSummary({ largeTargets, underlineLinks, toastTiming }: A11yPrefs) {
  const parts = [
    largeTargets && t`Larger controls`,
    underlineLinks && t`Underlined links`,
    toastTiming === 'longer' && t`Popups stay longer`,
    toastTiming === 'persist' && t`Popups stay until dismissed`,
  ].filter((part) => part !== false)
  return parts.length > 0 ? formatList(parts) : t`Standard`
}

/** `push` is null while it is not known. */
export function notificationSummary({ bell, total, push }: { bell: number; total: number; push: number | null | undefined }) {
  const inBell = t`Bell ${formatNumber(bell)} of ${formatNumber(total)}`
  if (push == null) return inBell
  return push === 0 ? t`${inBell}, push off` : t`${inBell}, push ${formatNumber(push)}`
}
