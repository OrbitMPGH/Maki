import { msg, plural, t } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { IconEye, IconEyeOff } from '../../lib/icons'
import { notifications } from '../../lib/toast'
import { useHideChecks, type HealthCheck, type HideFor } from '../../api/health'
import { formatWeekdayDate } from '../../format'
import { forget, willLeave, willReturn } from '../../lib/reflow'
import { hideStateOf } from '../../lib/healthHide'

export const HIDE_LABEL: Record<HideFor, MessageDescriptor> = {
  worse: msg`Until it gets worse`,
  week: msg`For a week`,
  good: msg`For good`,
}

/** How long a hidden check stays hidden. */
export function hiddenLabel(how: HideFor, until?: string | null): string {
  if (how === 'good') return t`Hidden for good`
  if (how === 'week' && until) {
    const day = formatWeekdayDate(until)
    return t`Hidden until ${day}`
  }
  return t`Hidden until it gets worse`
}

const WEEK_MS = 7 * 24 * 60 * 60 * 1000

/**
 * Hides checks, or shows them again with `null`, and offers Undo, which sends the state they had.
 * `reflowId` is the row that leaves the Needs you group with them.
 */
export function useHide(checks: HealthCheck[]) {
  const change = useHideChecks()
  const back = useHideChecks({ silent: true })
  return (ids: string[], how: HideFor | null, reflowId?: string) => {
    const before = hideStateOf(ids, checks)
    const named = checks.filter((c) => ids.includes(c.id))
    if (reflowId) willLeave(reflowId)
    // `mutateAsync`, because the callbacks of `mutate` are dropped when a second one follows at once.
    change.mutateAsync([{ ids, for: how }]).then(
      () =>
        notifications.undo({
          name: named.length === 1 ? named[0].message : plural(ids.length, { one: '# check', other: '# checks' }),
          icon: how ? IconEyeOff : IconEye,
          did: how ? hiddenLabel(how, new Date(Date.now() + WEEK_MS).toISOString()) : t`Shown again`,
          onUndo: async () => {
            if (reflowId) willReturn(reflowId)
            await back.mutateAsync(before)
          },
        }),
      () => {
        if (reflowId) forget(reflowId)
      },
    )
  }
}

export type Hide = ReturnType<typeof useHide>
