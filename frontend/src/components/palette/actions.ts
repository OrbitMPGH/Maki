import type { I18n } from '@lingui/core'
import { plural, t } from '@lingui/core/macro'
import { useMemo } from 'react'
import { useQueuePause, useQueueSummary } from '../../api/hooks'
import { untilText } from '../../api/queue'
import type { SeriesDto } from '../../api/types'
import { useAuth } from '../../auth/AuthProvider'
import { useLabel } from '../../i18n-context'
import { IconDatabase, IconDice5, IconMoon, IconPlayerPause, IconPlayerPlay } from '../../lib/icons'
import { isUnfinished, pickRandom } from '../../lib/lucky'
import { activeSeries } from '../../lib/series'
import { useThemeChoice } from '../../theme-context'
import { usePageActions, type PaletteAction } from './paletteActions'
import { actionFit, type Fit } from './rank'
import type { Part, Press, Row, Section } from './rows'
import type { Doer, PauseFor } from './useDoer'
import { ACTION_WORDS, listed } from './words'

/** What the window does whatever is typed, and what the page under it adds. */
export function useActions(
  doer: Doer,
  library: SeriesDto[] | undefined,
  go: (press: Extract<Press, { to: string }>) => void,
  i18n: I18n,
): PaletteAction[] {
  const { can } = useAuth()
  const managesQueue = can('ManageDownloadQueue')
  const pause = useQueuePause().data
  const summary = useQueueSummary(managesQueue).data
  const label = useLabel()
  const { background, backgrounds } = useThemeChoice()
  const page = usePageActions()
  const pool = useMemo(() => activeSeries(library ?? []).filter(isUnfinished), [library])

  return useMemo(() => {
    const words = (key: keyof typeof ACTION_WORDS) => listed(ACTION_WORDS[key], i18n)
    const paused = pause?.all
    const until = paused?.until ? untilText(paused.until) : null
    const waiting = summary?.active ?? 0
    const ground = backgrounds.find((b) => b.id === background)
    const downloads: PaletteAction = paused
      ? {
          id: 'resume',
          words: [...words('resume'), ...words('pause')],
          title: t`Resume downloads`,
          state: until ? t`Downloads paused until ${until}` : t`Downloads paused`,
          icon: IconPlayerPlay,
          allowed: managesQueue,
          run: () => doer.resume(paused.until),
        }
      : {
          id: 'pause',
          words: words('pause'),
          title: t`Pause downloads`,
          state: waiting > 0 ? plural(waiting, { one: '# download queued', other: '# downloads queued' }) : undefined,
          icon: IconPlayerPause,
          allowed: managesQueue && pause !== undefined,
          choices: [
            { id: 'manual', label: t`Until I resume` },
            { id: 'hour', label: t`For 1 hour` },
            { id: 'tomorrow', label: t`Until tomorrow morning` },
          ],
          run: (choice) => doer.pause(choice as PauseFor),
        }
    const all: PaletteAction[] = [
      ...page,
      downloads,
      {
        id: 'background',
        words: [...words('background'), ...backgrounds.map((b) => label(b.label))],
        title: t`Background`,
        state: ground && label(ground.label),
        icon: IconMoon,
        allowed: true,
        step: { kind: 'background' },
      },
      {
        id: 'backup',
        words: words('backup'),
        title: t`Back up now`,
        icon: IconDatabase,
        allowed: can('Admin'),
        run: doer.backUp,
      },
      {
        id: 'pick',
        words: words('pick'),
        title: t`Pick something for me`,
        state: t`Something unfinished in your library`,
        icon: IconDice5,
        allowed: pool.length > 0,
        run: async () => {
          const picked = pickRandom(pool)
          if (picked) go({ to: `/series/${picked.id}`, state: { lucky: true } })
        },
      },
    ]
    return all.filter((action) => action.allowed)
  }, [doer, go, i18n.locale, label, can, managesQueue, pause, summary?.active, background, backgrounds, page, pool])
}

export function actionRow(
  action: PaletteAction,
  section: Section,
  start: (key: string, action: PaletteAction, choice?: string) => void,
): Row {
  const key = `action-${action.id}`
  const does = action.step ? 'choose' : 'do'
  const parts = (action.choices ?? [{ id: 'do', label: action.title }]).map(
    ({ id, label }): Part => ({
      id,
      label,
      does,
      press: { act: () => start(key, action, action.choices ? id : undefined) },
    }),
  )
  return {
    look: 'action',
    key,
    section,
    icon: action.icon,
    title: action.title,
    line: action.state,
    parts: parts as [Part, ...Part[]],
  }
}

export const findActions = (actions: readonly PaletteAction[], typed: string) =>
  actions.flatMap((action): { action: PaletteAction; fit: Fit }[] => {
    const fit = actionFit(typed, action.title, action.words)
    return fit === null ? [] : [{ action, fit }]
  })
