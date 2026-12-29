import { useMemo, useState } from 'react'
import { Button } from '@mantine/core'
import { plural } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import { errorText } from '../../api/errorText'
import { useHoldHomeReading, useUndoHoldHomeReading } from '../../api/home'
import type { HomeReadingItem } from '../../api/hooks'
import { formatNumber } from '../../format'
import { IconPlayerPause } from '../../lib/icons'
import { forget, willLeave, willReturn } from '../../lib/reflow'
import { notifications } from '../../lib/toast'
import { nextUpLists, type NextUpFilter } from './nextUp'

/** Which part of Next up is shown. A filter that runs empty gives way to All, and is back when it has something again. */
export function useNextUp(items: HomeReadingItem[]) {
  const [picked, setPicked] = useState<NextUpFilter>('all')
  const lists = useMemo(() => nextUpLists(items), [items])
  const filter = lists[picked].length > 0 ? picked : 'all'
  return { filter, lists, shown: lists[filter], filtered: lists.near.length > 0 || lists.left.length > 0, pick: setPicked }
}

export type NextUp = ReturnType<typeof useNextUp>

export function NextUpFilters({ next }: { next: NextUp }) {
  const { t } = useLingui()
  const { filter, lists, pick } = next
  const names: Record<NextUpFilter, string> = { all: t`All`, near: t`Nearly caught up`, left: t`Left a while` }
  return (
    <div className="next-up-filters" role="group" aria-label={t`Filter Next up`}>
      {(['all', 'near', 'left'] as const).map(
        (key) =>
          lists[key].length > 0 && (
            <button key={key} type="button" className="home-pill" aria-pressed={key === filter} onClick={() => pick(key)}>
              {names[key]}
              <span className="next-up-filter-count">{formatNumber(lists[key].length)}</span>
            </button>
          ),
      )}
    </div>
  )
}

/** Puts everything Left a while shows on hold, with one Undo for all of it. */
export function HoldAll({ items, className }: { items: HomeReadingItem[]; className?: string }) {
  const { t } = useLingui()
  const hold = useHoldHomeReading()
  const undo = useUndoHoldHomeReading()

  const run = async () => {
    const listed = items.map((i) => `series:${i.seriesId}`)
    const first = items[0].seriesTitle
    const more = items.length - 1
    const names = more > 0 ? plural(more, { one: `${first} and # more`, other: `${first} and # more` }) : first
    willLeave(...listed)
    try {
      const { held } = await hold.mutateAsync(items.map((i) => i.seriesId))
      if (held.length === 0) return
      notifications.undo({
        autoClose: 8000,
        name: names,
        covers: items.map((i) => i.coverUrl),
        did: t`Put on hold`,
        onUndo: () => {
          willReturn(...listed)
          return undo.mutateAsync(held)
        },
      })
    } catch (error) {
      forget(...listed)
      const reason = errorText(error)
      notifications.show({ color: 'var(--danger)', message: t`Could not update ${names}: ${reason}` })
    }
  }

  return (
    <Button
      variant="default"
      size="xs"
      className={className}
      leftSection={<IconPlayerPause size={16} />}
      disabled={hold.isPending}
      onClick={() => void run()}
    >
      {plural(items.length, { one: 'Put # on hold', other: 'Put # on hold' })}
    </Button>
  )
}
