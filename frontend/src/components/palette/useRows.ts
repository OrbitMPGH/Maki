import { useDebouncedValue } from '@mantine/hooks'
import { t } from '@lingui/core/macro'
import { useLingui } from '@lingui/react'
import { useQueryClient } from '@tanstack/react-query'
import { useMemo } from 'react'
import { useLocation } from 'react-router-dom'
import { HOME_RAIL_LIMIT, useHomeReading, useSeries, type RecommendationItem } from '../../api/hooks'
import { continueReadingQuery } from '../../api/reader'
import type { SeriesDto } from '../../api/types'
import { useAuth } from '../../auth/AuthProvider'
import { titleIndex } from '../../lib/fuzzySearch'
import { IconPlus, IconSend } from '../../lib/icons'
import type { NavItem } from '../../nav'
import { useVisibleSettingsEntries } from '../../pages/settings/useVisibleSettingsEntries'
import { listState } from '../ui/ListState'
import { actionRow, findActions, useActions } from './actions'
import { parseAsked } from './asked'
import { useAskedRow } from './askedRows'
import { catalogueRows, useCatalogueAnswers } from './catalogueRows'
import type { ActionDone, PaletteAction } from './paletteActions'
import { findPages, findSettingRows, NOTIFICATIONS, pageRows, type Waiting } from './placeRows'
import { FIT, hasGoodMatch, mergeRanked, MOST_SERIES, rankSeries } from './rank'
import type { Press, Row } from './rows'
import { bestRow, coverRow, otherTitle, seriesRow, useNextChapter } from './seriesRows'
import type { Doer } from './useDoer'
import { vocabulary } from './words'

const MOST_COVERS = 5
/** One series is asked about once the typing has rested this long. */
const REST = 150

export interface Hands {
  doer: Doer
  go: (press: Extract<Press, { to: string }>) => void
  work: (key: string, run: () => Promise<ActionDone | void>) => void
  start: (key: string, action: PaletteAction, choice?: string) => void
  openTitle: (item: RecommendationItem) => void
  /** Enter on the row that waits for the catalogue. */
  wait: () => void
}

/** Everything the window lists for a text, from the top. */
export function useRows(typed: string, navItems: readonly NavItem[], waiting: Waiting, hands: Hands) {
  const { i18n } = useLingui()
  const { can } = useAuth()
  const queryClient = useQueryClient()
  const { pathname } = useLocation()
  const { doer, go, work, start, openTitle, wait } = hands
  const [restedText] = useDebouncedValue(typed, REST)
  const rested = restedText === typed

  const seriesQuery = useSeries()
  const library = seriesQuery.data
  const readingQuery = useHomeReading(HOME_RAIL_LIMIT, true, true)
  const reading = readingQuery.data?.continueReading
  const readingOf = useMemo(() => new Map((reading ?? []).map((item) => [item.seriesId, item])), [reading])
  const titlesOf = useMemo(
    () =>
      titleIndex(library ?? [], (s) => [
        s.title, s.displayTitle, s.sortTitle, s.originalTitle, ...(s.altTitleNames ?? []),
      ]),
    [library],
  )
  const ownedBy = useMemo(
    () => new Map((library ?? []).flatMap((s) => (s.mangaBakaId === null ? [] : [[String(s.mangaBakaId), s] as const]))),
    [library],
  )
  const pageSeries = useMemo(() => {
    const id = Number(/^\/series\/(\d+)/.exec(pathname)?.[1])
    return library?.find((s) => s.id === id)
  }, [library, pathname])

  // The words of the app's language, which `i18n` holds without changing itself.
  const words = useMemo(() => vocabulary(i18n), [i18n, i18n.locale])
  const asked = useMemo(() => parseAsked(typed, words), [typed, words])
  const series = useMemo(() => {
    const whole = rankSeries(library ?? [], typed, titlesOf)
    const named = asked?.name ? rankSeries(library ?? [], asked.name, titlesOf) : []
    // "kubo 54" is no title, "kubo" is.
    const byName = named.length > 0 && !whole.some(({ fit }) => fit <= FIT.contains)
    // Without a word that asks for something, a series one typo away isn't meant.
    const first = named[0]
    const target = !asked?.name ? pageSeries : first && (asked.verb || first.fit <= FIT.contains) ? first.item : undefined
    return { found: byName ? named : whole, by: byName && asked ? asked.name : typed, isTitle: hasGoodMatch(whole), target }
  }, [library, typed, titlesOf, asked, pageSeries])

  const askedRow = useAskedRow(asked, series.target, rested, hands, i18n.locale)
  const actions = useActions(doer, library, go, i18n)
  const settings = useVisibleSettingsEntries()

  const merged = useMemo(() => {
    if (!typed) return []
    const render = i18n._.bind(i18n)
    const places = findSettingRows(settings, typed, render)
    const rows = mergeRanked<Row>({
      series: series.found
        .slice(0, MOST_SERIES)
        .map(({ item, fit }) => ({ fit, row: seriesRow(item, readingOf.get(item.id), otherTitle(item, series.by)) })),
      page: findPages(navItems, typed, i18n, waiting),
      setting: places.found,
      action: [
        ...(askedRow && series.isTitle ? [{ row: askedRow, fit: FIT.starts }] : []),
        ...findActions(actions, typed).map(({ action, fit }) => ({ fit, row: actionRow(action, null, start) })),
      ],
    })
    // "frieren 12" asks for that chapter, however well "frieren" fits. "Mob Psycho 100" is a title first.
    if (askedRow && !series.isTitle) rows.unshift(askedRow)
    return places.more ? [...rows, places.more] : rows
  }, [typed, series, readingOf, navItems, i18n, i18n.locale, waiting, settings, askedRow, actions, start])

  const first = merged[0]
  const best = first?.look === 'series' ? first : undefined
  const bestReading = best && readingOf.get(best.series.id)
  const next = useNextChapter(best?.series, bestReading, rested)

  const mayAdd = navItems.some((item) => item.path === '/add')
  const answers = useCatalogueAnswers(typed, asked?.name ?? '', library !== undefined && mayAdd && !hasGoodMatch(series.found))

  const rows = useMemo((): Row[] => {
    if (!typed) {
      const isAdd = (item: NavItem) => item.path === '/add'
      const offer = (id: string) => actions.filter((a) => a.id === id).map((a) => actionRow(a, 'do', start))
      return [
        ...(reading ?? []).slice(0, MOST_COVERS).map(coverRow),
        ...offer('resume'),
        ...pageRows(navItems.filter(isAdd), i18n, 'do', waiting),
        ...offer('pick'),
        ...pageRows([...navItems.filter((item) => !isAdd(item)), NOTIFICATIONS], i18n, 'pages', waiting),
      ]
    }
    const readNext = (of: SeriesDto) =>
      work(`series-${of.id}`, async () => {
        const found = await queryClient.fetchQuery(continueReadingQuery(of.id))
        go({ to: found ? `/read/${found.chapterId}` : `/series/${of.id}` })
      })
    const shown = new Set(merged.flatMap((row) => (row.look === 'series' ? [row.series.id] : [])))
    const list = [
      ...(best ? [bestRow(best.series, bestReading, best.alt, next, readNext), ...merged.slice(1)] : merged),
      ...catalogueRows(answers, ownedBy, shown, openTitle, wait),
    ]
    if (!mayAdd) return list
    const all = answers.phase !== 'off'
    const { query } = answers
    const title = all ? t`See all results for “${query}”` : t`Search for “${query}”`
    const adds = can('AddSeries')
    return [
      ...list,
      {
        look: 'line',
        key: 'search-metadata',
        section: list.at(-1)?.section === 'catalogue' ? 'catalogue' : null,
        icon: adds ? IconPlus : IconSend,
        title,
        plain: true,
        line: adds ? t`Add series` : t`Request series`,
        parts: [
          {
            id: 'open',
            label: title,
            does: 'open',
            // Nothing of last time's filters: a title they hide would look like one that isn't there.
            press: { to: '/add', state: { catalogueSeed: { sort: 'popular', filters: {}, query } } },
          },
        ],
      },
    ]
  }, [
    typed, navItems, reading, actions, start, i18n, i18n.locale, waiting, merged, best, bestReading, next, answers,
    ownedBy, openTitle, wait, mayAdd, can, work, go, queryClient,
  ])

  const seriesPhase = listState(seriesQuery)
  return {
    rows,
    /** The list's first row isn't known yet, so nothing is chosen and Enter waits. */
    unsettled: typed ? seriesPhase === 'pending' : readingQuery.isPending && readingQuery.fetchStatus === 'fetching',
    /** What the series' titles are marked with. */
    marks: series.by,
    library,
    seriesPhase,
    seriesQuery,
  }
}
