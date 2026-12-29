import { useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { randomUUID } from '../../lib/uuid'
import { ApiError, archivedExistsSeriesId } from '../../api/client'
import { useAddSeries, useLibrarySettings, type MangaBakaDetail, type RecommendationItem } from '../../api/hooks'
import { useUpgradeProfiles, type UpgradeProfileDto } from '../../api/upgrades'
import { useRootFolderRoute } from '../../api/rootFolderRules'
import { useApplyAnimeResumeAfterAdd } from '../../api/animeResume'
import { useAuth } from '../../auth/AuthProvider'
import type { RootFolder, SeriesDto } from '../../api/types'
import type { IncognitoMode } from '../ui/incognito'
import { beginAdd, dropAdd, followAdd, useAddUndone } from './followAdds'

/** What the reader chose for one title. Null means not chosen, so a default or a rule still decides. */
interface Choices {
  /** The title these belong to; the next title starts over. */
  providerId: string | null
  /** Its own object per title opened, so an answer that arrives late can tell whether it is still shown. */
  visit: object
  rootFolderId: string | null
  monitorMode: string | null
  upgradeProfileId: string | null
  incognito: IncognitoMode | null
  markAnimeWatched: boolean
  adding: boolean
  addedSeriesId: number | null
  archivedSeriesId: number | null
}

const untouched = (providerId: string | null): Choices => ({
  providerId,
  visit: {},
  rootFolderId: null,
  monitorMode: null,
  upgradeProfileId: null,
  incognito: null,
  // On by default: it is only offered when the reader finished the anime.
  markAnimeWatched: true,
  adding: false,
  addedSeriesId: null,
  archivedSeriesId: null,
})

export type AddOutcome =
  /** In the library now. */
  | 'added'
  /** There is an archived copy; `archivedSeriesId` names it. */
  | 'archived'
  /** Refused, and the reason is on screen as a toast. */
  | 'failed'
  /** Nothing was sent: no folder, already being added, or in the library already. */
  | 'skipped'

export interface AddToLibrary {
  /** Whether this person may add series. Without it the panel asks an admin instead. */
  canAdd: boolean
  rootFolders: RootFolder[] | undefined
  /** The folder it goes to: the chosen one, else the one a rule picks, else the first. */
  rootFolderId: string | null
  setRootFolderId: (id: string) => void
  /** The chosen mode, else the instance's default. */
  monitorMode: string
  setMonitorMode: (mode: string) => void
  upgradeProfiles: UpgradeProfileDto[] | undefined
  /** Null follows the instance's default profile. */
  upgradeProfileId: string | null
  setUpgradeProfileId: (id: string | null) => void
  incognito: IncognitoMode
  /** The content rating rule picked `incognito`, not the reader. */
  incognitoByRule: boolean
  setIncognito: (mode: IncognitoMode) => void
  animeResume: MangaBakaDetail['animeResume']
  markAnimeWatched: boolean
  setMarkAnimeWatched: (on: boolean) => void
  /** The copy in the library, whichever way it is known: owned already, added here, or archived. */
  seriesId: number | null
  /** From an add made here. The series list feeds the same id back once it has refetched. */
  addedSeriesId: number | null
  /** The archived copy an add ran into. */
  archivedSeriesId: number | null
  adding: boolean
  add: () => Promise<AddOutcome>
}

/**
 * The add flow for the title a window shows: its settings, the defaults that arrive late, and the
 * add itself. Everything starts over when the title changes. Asks for nothing while `item` is null.
 */
export function useAddToLibrary(
  item: RecommendationItem | null,
  /** Undefined until the detail request lands. */
  detail: MangaBakaDetail | undefined,
  {
    inLibrarySeriesId: listedSeriesId,
    rootFolders,
    addedFrom = 'library',
  }: {
    /** Library series id if already owned, null or undefined otherwise. */
    inLibrarySeriesId: number | null | undefined
    rootFolders: RootFolder[] | undefined
    addedFrom?: 'recommendation' | 'library'
  },
): AddToLibrary {
  const { can } = useAuth()
  const canAdd = can('AddSeries')
  // The series list still names a series that Undo just took out, until it has refetched.
  const inLibrarySeriesId = useAddUndone(listedSeriesId) ? null : listedSeriesId
  const queryClient = useQueryClient()
  const addSeries = useAddSeries()
  const applyAnimeResume = useApplyAnimeResumeAfterAdd()
  const shown = item !== null
  const { data: librarySettings } = useLibrarySettings(shown)
  const { data: upgradeProfiles } = useUpgradeProfiles(shown)
  const { data: route } = useRootFolderRoute(
    canAdd && inLibrarySeriesId == null ? item?.providerId : null,
    addedFrom,
  )

  const providerId = item?.providerId ?? null
  const [kept, setChoices] = useState(() => untouched(providerId))
  let choices = kept
  if (kept.providerId !== providerId) {
    choices = untouched(providerId)
    setChoices(choices)
  }
  const { visit } = choices
  const change = (patch: Partial<Choices>) => setChoices((now) => (now.visit === visit ? { ...now, ...patch } : now))
  /** Sticky for one title, so a retry cannot add it twice. */
  const mutationId = useRef<{ visit: object; id: string } | null>(null)

  const ruleFolder = rootFolders?.find((f) => f.id === route?.rootFolderId)
  const defaultFolder = ruleFolder ?? rootFolders?.[0]
  const rootFolderId = choices.rootFolderId ?? (defaultFolder ? String(defaultFolder.id) : null)
  // Settings, Library, "Incognito by content rating". The rating comes with the detail.
  const ratingRule = detail?.contentRating ? librarySettings?.incognitoByRating?.[detail.contentRating] : undefined
  const incognito = choices.incognito ?? ratingRule ?? 'Off'
  const animeResume = detail?.animeResume ?? null
  const undone = useAddUndone(choices.addedSeriesId)
  const addedSeriesId = undone ? null : choices.addedSeriesId
  const seriesId = inLibrarySeriesId ?? addedSeriesId ?? choices.archivedSeriesId

  const add = async (): Promise<AddOutcome> => {
    if (!item || !rootFolderId || choices.adding || seriesId != null) return 'skipped'
    const title = detail?.title ?? item.title
    // The id of an add that Undo took back stands for a series that is gone.
    if (undone || mutationId.current?.visit !== visit) mutationId.current = { visit, id: randomUUID() }
    change({ adding: true, addedSeriesId: null })
    const ticket = beginAdd(item.providerId)
    let series: SeriesDto
    try {
      // The promise, not per-call callbacks: those are skipped once the window has gone, and the
      // toast and the watched episodes must not be.
      series = await addSeries.mutateAsync({
        metadataProviderId: item.providerId,
        rootFolderId: Number(rootFolderId),
        monitored: choices.monitorMode !== 'None',
        // Unset leaves the instance's default to the server.
        monitorNewItems: choices.monitorMode ?? undefined,
        // Unset leaves the content rating rules to the server, which knows the rating before this window does.
        incognito: choices.incognito ?? undefined,
        addedFrom,
        clientMutationId: mutationId.current.id,
        upgradeProfileId: choices.upgradeProfileId ? Number(choices.upgradeProfileId) : null,
      })
    } catch (error) {
      dropAdd(ticket)
      // 410: this mutation id belongs to an add that went through and was deleted since. Kept, every
      // later press would fail the same way.
      if (error instanceof ApiError && error.status === 410 && mutationId.current?.visit === visit) {
        mutationId.current = null
      }
      const archivedSeriesId = archivedExistsSeriesId(error)
      if (archivedSeriesId == null) {
        change({ adding: false })
        return 'failed'
      }
      change({ adding: false, archivedSeriesId })
      void queryClient.invalidateQueries({ queryKey: ['series'] })
      return 'archived'
    }
    change({ adding: false, addedSeriesId: series.id })
    const mine = followAdd(
      ticket,
      series,
      { providerId: item.providerId, title, cover: item.thumbUrl ?? item.coverUrl },
      {
        hearsQueue: can('Admin'),
        mayRemove: can('DeleteSeries'),
        mayStopQueue: can('ManageDownloadQueue'),
        mayChooseSource: can('ManageSources'),
      },
      queryClient,
    )
    if (mine && animeResume && choices.markAnimeWatched) applyAnimeResume.mutate({ seriesId: series.id })
    return 'added'
  }

  return {
    canAdd,
    rootFolders,
    rootFolderId,
    setRootFolderId: (id) => change({ rootFolderId: id }),
    monitorMode: choices.monitorMode ?? librarySettings?.newSeriesMonitorMode ?? 'All',
    setMonitorMode: (mode) => change({ monitorMode: mode }),
    upgradeProfiles,
    upgradeProfileId: choices.upgradeProfileId,
    setUpgradeProfileId: (id) => change({ upgradeProfileId: id }),
    incognito,
    incognitoByRule: choices.incognito === null && ratingRule !== undefined && ratingRule !== 'Off',
    setIncognito: (mode) => change({ incognito: mode }),
    animeResume,
    markAnimeWatched: choices.markAnimeWatched,
    setMarkAnimeWatched: (on) => change({ markAnimeWatched: on }),
    seriesId,
    addedSeriesId,
    archivedSeriesId: choices.archivedSeriesId,
    adding: choices.adding,
    add,
  }
}
