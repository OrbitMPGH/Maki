import { msg, plural, t } from '@lingui/core/macro'
import { useLingui } from '@lingui/react'
import { useMemo } from 'react'
import { useRefreshSeries } from '../../api/hooks'
import type { SeriesDto } from '../../api/types'
import { usePaletteActions, type PaletteAction } from '../../components/palette/paletteActions'
import { IconRefresh, IconStar } from '../../lib/icons'
import { isArchived } from '../../lib/series'

const CHECK = msg({ message: 'check, refresh', comment: 'Words typed into the search window, separated by commas.' })
const RATE = msg({ message: 'rate, score, my rating', comment: 'Words typed into the search window, separated by commas.' })
const words = (local: string, english: string) => `${local},${english}`.split(',').map((word) => word.trim())

/** What the search window does for the series this page shows, without its name typed. */
export function useSeriesPaletteActions(series: SeriesDto | undefined, canCheck: boolean) {
  const { i18n } = useLingui()
  const { mutateAsync: refresh } = useRefreshSeries({ silent: true })
  const id = series?.id
  const title = series?.displayTitle
  const archived = series !== undefined && isArchived(series)
  usePaletteActions(
    useMemo((): PaletteAction[] => {
      if (id === undefined || !title) return []
      return [
        {
          id: 'check-series',
          words: words(i18n._(CHECK), 'check, refresh'),
          title: t`Check for chapters`,
          state: title,
          icon: IconRefresh,
          allowed: canCheck && !archived,
          run: async () => {
            const { newChapters } = await refresh(id)
            return {
              name: title,
              did: plural(newChapters, { one: 'Refreshed, # new chapter', other: 'Refreshed, # new chapters' }),
            }
          },
        },
        {
          id: 'rate-series',
          words: words(i18n._(RATE), 'rate, score, my rating'),
          title: t`Rate this series`,
          state: title,
          icon: IconStar,
          allowed: true,
          step: { kind: 'rate', seriesId: id },
        },
      ]
    }, [id, title, archived, canCheck, refresh, i18n, i18n.locale]),
  )
}
