import { useEffect, useEffectEvent, useLayoutEffect, useRef, useState, type RefObject } from 'react'
import { createPortal } from 'react-dom'
import { randomUUID } from '../../lib/uuid'
import { useNavigate } from 'react-router-dom'
import { useQueryClient } from '@tanstack/react-query'
import { Badge, Button, Group, SegmentedControl, Stack, Switch, Text } from '@mantine/core'
import { notifications, okToast } from '../../lib/toast'
import { IconArrowRight, IconCheck, IconClock, IconEye, IconEyeOff, IconFolder, IconPlus, IconRanking } from '../../lib/icons'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_CSS, pacedMs } from '../../lib/motion'
import { rememberCoverFlight } from '../../lib/pageTransition'
import { useAddSeries, useLibrarySettings, type MangaBakaDetail, type RecommendationItem } from '../../api/hooks'
import { ApiError, archivedExistsSeriesId } from '../../api/client'
import { useUpgradeProfiles } from '../../api/upgrades'
import { useRootFolderRoute } from '../../api/rootFolderRules'
import { useCreateSeriesRequest, useSeriesRequests, type SeriesRequest } from '../../api/requests'
import { useApplyAnimeResumeAfterAdd } from '../../api/animeResume'
import { useAuth } from '../../auth/AuthProvider'
import type { RootFolder } from '../../api/types'
import { RequestForm } from '../RequestForm'
import { Trans, useLingui } from '@lingui/react/macro'
import { useIncognitoOptions, type IncognitoMode } from '../ui/incognito'
import { useLabel } from '../../i18n-context'
import { INCOGNITO_HELP, MONITOR_HELP, MONITOR_OPTIONS, MONITOR_SHORT } from '../series/SeriesActionsMenu'
import { PanelTitle } from '../ui/PanelTitle'
import { DrillPanes } from '../ui/DrillPanes'
import { DrillBack, DrillChoices, DrillField, DrillRow, useDrillPages } from '../ui/DrillPanel'
import { formatBytes } from '../../format'
import { RestoreArchivedButton, useIsArchivedSeries } from './ArchivedRestore'
import { Callout } from '../ui/Callout'
import { Tooltip } from '../ui/Tooltip'

type AddPage = 'main' | 'folder' | 'incognito' | 'automation' | 'quality'
const ADD_PARENTS: Record<AddPage, AddPage> = { main: 'main', folder: 'main', incognito: 'main', automation: 'main', quality: 'automation' }
const INSTANCE_DEFAULT = 'default'

export function DiscoverLibraryRail({ item, detail, inLibrarySeriesId, rootFolders, onClose, addedFrom, barSlot, onDeepChange, posterRef, barPosterRef }:  {
  item: RecommendationItem; detail: MangaBakaDetail | undefined; inLibrarySeriesId: number | null | undefined;
  rootFolders: RootFolder[] | undefined; onClose: () => void; addedFrom?: 'recommendation' | 'library'; barSlot?: HTMLElement | null;
  onDeepChange?: (deep: boolean) => void; posterRef?: RefObject<HTMLImageElement | null>; barPosterRef?: RefObject<HTMLImageElement | null>;
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const navigate = useNavigate()
  const { can } = useAuth()
  const incognitoOptions = useIncognitoOptions()
  const queryClient = useQueryClient()
  const addSeries = useAddSeries()
  const addMutationId = useRef<string | null>(null)
  const createRequest = useCreateSeriesRequest()
  const applyAnimeResume = useApplyAnimeResumeAfterAdd()
  const { data: librarySettings } = useLibrarySettings()
  const { data: upgradeProfiles } = useUpgradeProfiles()
  const canAdd = can('AddSeries')
  const { data: myRequests } = useSeriesRequests('all', !canAdd)
  const [rootFolderId, setRootFolderId] = useState<string | null>(null)
  const [rootFolderPinned, setRootFolderPinned] = useState(false)
  const { data: route } = useRootFolderRoute(canAdd && inLibrarySeriesId == null ? item.providerId : null, addedFrom ?? 'library')
  const [upgradeProfileId, setUpgradeProfileId] = useState<string | null>(null)
  const [monitorMode, setMonitorMode] = useState<string | null>(null)
  const [markAnimeWatched, setMarkAnimeWatched] = useState(true)
  const [incognito, setIncognito] = useState<IncognitoMode | null>(null)
  const [incognitoPinned, setIncognitoPinned] = useState(false)
  const [chapterStart, setChapterStart] = useState<number | ''>('')
  const [chapterEnd, setChapterEnd] = useState<number | ''>('')
  const [note, setNote] = useState('')
  const [addedSeriesId, setAddedSeriesId] = useState<number | null>(null)
  const [confirmingAdd, setConfirmingAdd] = useState(false)
  const confirmTimerRef = useRef<number | undefined>(undefined)
  const prevHeightRef = useRef<number | null>(null)
  const [archivedSeriesId, setArchivedSeriesId] = useState<number | null>(null)
  useEffect(() => () => window.clearTimeout(confirmTimerRef.current), [])
  useEffect(() => { if (rootFolders && rootFolders.length > 0 && !rootFolderId) { setRootFolderId(String(rootFolders[0].id)) } }, [rootFolders, rootFolderId])
  // A root folder rule that matches this series preselects its folder; the reader can still change it.
  const routedFolderId = route?.rootFolderId
  useEffect(() => { if (!rootFolderPinned && routedFolderId != null && rootFolders?.some((f) => f.id === routedFolderId)) { setRootFolderId(String(routedFolderId)) } }, [routedFolderId, rootFolders, rootFolderPinned])
  const ratingRule = detail?.contentRating ? librarySettings?.incognitoByRating?.[detail.contentRating] : undefined
  useEffect(() => { if (!incognitoPinned) { setIncognito(ratingRule ?? 'Off') } }, [ratingRule, incognitoPinned])
  const seriesId = inLibrarySeriesId ?? addedSeriesId ?? archivedSeriesId
  const showOwned = seriesId != null && !confirmingAdd
  const archived = useIsArchivedSeries(seriesId)
  const shownMonitorMode = monitorMode ?? librarySettings?.newSeriesMonitorMode ?? 'All'
  const myRequest = latestRequestFor([...(myRequests ?? []), ...(createRequest.data ? [createRequest.data] : [])], item.providerId)
  const resolutionNote = myRequest?.resolutionNote
  const title = detail?.title ?? item.title
  const animeResume = detail?.animeResume ?? null
  const goToLibrary = (fromBar = false) => {
    if (seriesId != null) {
      const coverEl = fromBar ? (barPosterRef?.current ?? posterRef?.current ?? null) : (posterRef?.current ?? barPosterRef?.current ?? null)
      rememberCoverFlight(seriesId, coverEl)
      onClose()
      navigate(`/series/${seriesId}`)
    }
  }
  const add = () => {
    if (!rootFolderId || confirmingAdd || addSeries.isPending) return
    addMutationId.current ??= randomUUID()
    void addSeries
      .mutateAsync({
        metadataProviderId: item.providerId, rootFolderId: Number(rootFolderId), monitored: monitorMode !== 'None',
        monitorNewItems: monitorMode ?? undefined, incognito: incognito ?? 'Off', addedFrom: addedFrom ?? 'library',
        clientMutationId: addMutationId.current, upgradeProfileId: upgradeProfileId ? Number(upgradeProfileId) : null,
      })
      .then(
        (series) => {
          setAddedSeriesId(series.id)
          if (reduceMotion()) { setConfirmingAdd(false) } else {
            setConfirmingAdd(true)
            window.clearTimeout(confirmTimerRef.current)
            confirmTimerRef.current = window.setTimeout(() => { prevHeightRef.current = panelRef.current?.offsetHeight ?? null; setConfirmingAdd(false) }, 650)
          }
          if (animeResume && markAnimeWatched) applyAnimeResume.mutate({ seriesId: series.id })
          const warnings = series.warnings ?? []
          notifications.show({
            title: t`Added ${title}`, message: warnings.length > 0 ? warnings.join(' ') : t`Now in your library. Matching sources in the background.`,
            color: warnings.length > 0 ? 'var(--warn)' : 'var(--ok)', autoClose: warnings.length > 0 ? false : undefined,
          })
        },
        (error: unknown) => {
          if (error instanceof ApiError && error.status === 410) addMutationId.current = null
          const archivedId = archivedExistsSeriesId(error)
          if (archivedId != null) { setArchivedSeriesId(archivedId); void queryClient.invalidateQueries({ queryKey: ['series'] }) }
        },
      )
  }
  const request = () => {
    createRequest.mutate(
      {
        kind: 'NewSeries', metadataProviderId: item.providerId, chapterStart: chapterStart === '' ? null : chapterStart,
        chapterEnd: chapterEnd === '' ? null : chapterEnd, note: note.trim() || null,
      },
      { onSuccess: () => { okToast(t`An admin will see it on the Requests page.`, t`Requested ${title}`) }, },
    )
  }
  const pages = useDrillPages<AddPage>('main', ADD_PARENTS)
  const panelRef = useRef<HTMLDivElement>(null)
  const ownedContentRef = useRef<HTMLDivElement>(null)
  const deep = pages.depth > 0
  const pageBack = useEffectEvent(() => pages.back())
  const pageReset = useEffectEvent(() => pages.reset())
  useLayoutEffect(() => {
    if (!showOwned || prevHeightRef.current == null) return
    const fromHeight = prevHeightRef.current
    prevHeightRef.current = null
    const panel = panelRef.current
    if (!panel || reduceMotion() || !panel.animate) return
    const toHeight = panel.offsetHeight
    const duration = pacedMs(DUR.slide)
    const anims: Animation[] = []
    if (Math.abs(fromHeight - toHeight) > 2) {
      panel.style.overflow = 'hidden'
      const hAnim = panel.animate([{ height: `${fromHeight}px` }, { height: `${toHeight}px` }], { duration, easing: EASE_CSS })
      const clearOverflow = () => panel.style.removeProperty('overflow')
      hAnim.finished.then(clearOverflow, clearOverflow)
      anims.push(hAnim)
    }
    const content = ownedContentRef.current
    if (content?.animate) {
      anims.push(content.animate([{ opacity: 0, transform: 'translateY(4px)' }, { opacity: 1, transform: 'none' }], { duration: pacedMs(DUR.medium), easing: EASE_CSS }))
    }
    return () => {
      for (const a of anims) a.cancel()
      panel.style.removeProperty('overflow')
    }
  }, [showOwned])
  useLayoutEffect(() => { onDeepChange?.(deep) }, [deep, onDeepChange])
  useEffect(() => () => onDeepChange?.(false), [onDeepChange])
  useEffect(() => {
    if (!deep) return
    const card = panelRef.current?.closest('.discover-action-card') ?? panelRef.current
    const outside = (e: Event) => { if (card && e.target instanceof Node && !card.contains(e.target)) pageReset() }
    const escape = (e: KeyboardEvent) => { if (e.key === 'Escape' && !e.defaultPrevented) pageBack() }
    document.addEventListener('pointerdown', outside, true)
    document.addEventListener('focusin', outside, true)
    window.addEventListener('keydown', escape)
    return () => { document.removeEventListener('pointerdown', outside, true); document.removeEventListener('focusin', outside, true); window.removeEventListener('keydown', escape) }
  }, [deep])
  const incognitoLabel = incognitoOptions.find((o) => o.value === (incognito ?? 'Off'))?.label
  const profileName = upgradeProfiles?.find((p) => String(p.id) === upgradeProfileId)?.name
  const monitorShort = renderLabel(MONITOR_SHORT[shownMonitorMode] ?? shownMonitorMode)
  const automationValue = profileName ? t`${monitorShort}, ${profileName}` : monitorShort
  const barAction =
    showOwned ? (
      <Button size="sm" variant="light" rightSection={<IconArrowRight size={16} />} onClick={() => goToLibrary(true)}>
        {addedSeriesId != null ? <Trans>Go to series</Trans> : <Trans>View in library</Trans>}
      </Button>
    ) : confirmingAdd ? (
      <Button className="discover-bar-add" size="sm" color="var(--ok)" c="var(--ok-on)" leftSection={<IconCheck size={16} />} onClick={add}><Trans>Added</Trans></Button>
    ) : canAdd && rootFolders !== undefined && rootFolders.length > 0 ? (
      <Button className="discover-bar-add" size="sm" leftSection={<IconPlus size={16} />} onClick={add} loading={addSeries.isPending} disabled={!rootFolderId}>
        <Trans>Add to library</Trans>
      </Button>
    ) : null
  return (
    <div className="discover-add-panel" ref={panelRef}>
      {barSlot && barAction && createPortal(barAction, barSlot)}
      {showOwned && archived ? (
        <>
          <Group gap="sm" justify="space-between" wrap="nowrap">
            <PanelTitle order={2}><Trans>In your library</Trans></PanelTitle>
            <Badge color="var(--neutral)" variant="light"><Trans context="series">Archived</Trans></Badge>
          </Group>
          <Stack gap="xs" mt="md">
            <RestoreArchivedButton seriesId={seriesId} fullWidth />
            <Button fullWidth variant="default" rightSection={<IconArrowRight size={16} />} onClick={() => goToLibrary(false)}><Trans>View series</Trans></Button>
          </Stack>
        </>
      ) : showOwned ? (
        <div ref={ownedContentRef}>
          <PanelTitle order={2}><Trans>In your library</Trans></PanelTitle>
          <Button mt="md" fullWidth variant="light" rightSection={<IconArrowRight size={16} />} onClick={() => goToLibrary(false)}>
            {addedSeriesId != null ? <Trans>Go to series</Trans> : <Trans>View in library</Trans>}
          </Button>
        </div>
      ) : canAdd && !can('Admin') && rootFolders !== undefined && rootFolders.length === 0 ? (
        <>
          <PanelTitle order={2}><Trans>Add to library</Trans></PanelTitle>
          <Callout tone="warn" role="alert" mt="md">
            <Trans>
              You can add series, but no root folder has been granted to you yet. Ask an admin to
              grant you one, or to add this title.
            </Trans>
          </Callout>
        </>
      ) : canAdd && can('Admin') && rootFolders !== undefined && rootFolders.length === 0 ? (
        <>
          <PanelTitle order={2}><Trans>Add to library</Trans></PanelTitle>
          <Callout
            tone="warn" role="alert" mt="md"
            actions={
              <Button size="xs" variant="default" onClick={() => { onClose(); navigate('/settings?tab=library&s=root-folders') }}>
                <Trans>Open library settings</Trans>
              </Button>
            }
          >
            <Trans>There is no root folder to add series to yet. Add one in Settings, Library.</Trans>
          </Callout>
        </>
      ) : canAdd ? (
        <Stack gap={0}>
          <div className="discover-add-pages">
            <DrillPanes page={pages.page} depth={pages.depth} bleed={6}>
              {pages.page === 'main' && (
                <>
                  <DrillRow
                    ref={pages.rowRef('folder')} icon={IconFolder} label={<Trans>Folder</Trans>}
                    value={rootFolders?.find((f) => String(f.id) === rootFolderId)?.path} onClick={() => pages.open('folder')}
                  />
                  <DrillRow ref={pages.rowRef('incognito')} icon={IconEyeOff} label={<Trans>Incognito</Trans>} value={incognitoLabel} onClick={() => pages.open('incognito')} />
                  <DrillRow ref={pages.rowRef('automation')} icon={IconEye} label={<Trans>Automation</Trans>} value={automationValue} onClick={() => pages.open('automation')} />
                  {animeResume && (
                    <div className="discover-add-switch"><AnimeWatchedSwitch coveredTo={animeResume.coveredTo} checked={markAnimeWatched} onChange={setMarkAnimeWatched} /></div>
                  )}
                </>
              )}
              {pages.page === 'folder' && (
                <>
                  <DrillBack ref={pages.backRef} title={<Trans>Folder</Trans>} onBack={pages.back} />
                  <div className="drill-scroll">
                    <DrillChoices
                      label={t`Folder`} value={rootFolderId ?? ''}
                      options={(rootFolders ?? []).map((f) => {
                        const free = formatBytes(f.freeSpace)
                        return { value: String(f.id), label: f.path, hint: !f.accessible ? t`Not reachable right now` : f.freeSpace != null ? t`${free} free` : undefined, }
                      })}
                      onPick={(value) => { setRootFolderId(value); setRootFolderPinned(true); pages.back() }}
                    />
                  </div>
                </>
              )}
              {pages.page === 'incognito' && (
                <>
                  <DrillBack ref={pages.backRef} title={<Trans>Incognito</Trans>} onBack={pages.back} />
                  <DrillChoices
                    label={t`Incognito`} value={incognito ?? 'Off'}
                    options={incognitoOptions.map(({ value, label }) => ({ value, label, hint: INCOGNITO_HELP[value] && renderLabel(INCOGNITO_HELP[value]) }))}
                    onPick={(value) => { setIncognitoPinned(true); setIncognito(value as IncognitoMode); pages.back() }}
                  />
                  {!incognitoPinned && ratingRule && ratingRule !== 'Off' && (
                    <Text size="xs" c="var(--ink-3)" px={10} pt={4} pb={6}><Trans>Picked by your content rating rule in Settings.</Trans></Text>
                  )}
                </>
              )}
              {pages.page === 'automation' && (
                <>
                  <DrillBack ref={pages.backRef} title={<Trans>Automation</Trans>} onBack={pages.back} />
                  <DrillField icon={IconEye} title={<Trans>Monitor</Trans>} help={MONITOR_HELP[shownMonitorMode] && renderLabel(MONITOR_HELP[shownMonitorMode])}>
                    <SegmentedControl
                      aria-label={t`Monitor`} fullWidth size="xs" value={shownMonitorMode} onChange={setMonitorMode}
                      data={MONITOR_OPTIONS.map(({ value }) => ({ value, label: renderLabel(MONITOR_SHORT[value]) }))}
                    />
                  </DrillField>
                  <DrillRow
                    ref={pages.rowRef('quality')} icon={IconRanking} label={<Trans>Quality profile</Trans>}
                    value={profileName ?? t`Instance default`} onClick={() => pages.open('quality')}
                  />
                </>
              )}
              {pages.page === 'quality' && (
                <>
                  <DrillBack ref={pages.backRef} title={<Trans>Quality profile</Trans>} onBack={pages.back} />
                  <div className="drill-scroll">
                    <DrillChoices
                      label={t`Quality profile`} value={upgradeProfileId ?? INSTANCE_DEFAULT}
                      options={[
                        { value: INSTANCE_DEFAULT, label: t`Instance default`, hint: t`Follows the default profile set in Settings.`, },
                        ...(upgradeProfiles ?? []).map((p) => ({ value: String(p.id), label: p.name, hint: p.description ?? undefined })),
                      ]}
                      onPick={(value) => { setUpgradeProfileId(value === INSTANCE_DEFAULT ? null : value); pages.back() }}
                    />
                  </div>
                </>
              )}
            </DrillPanes>
          </div>
          <Button
            fullWidth mt="sm" size="md" color={confirmingAdd ? 'var(--ok)' : undefined} c={confirmingAdd ? 'var(--ok-on)' : undefined}
            leftSection={confirmingAdd ? <IconCheck size={18} /> : <IconPlus size={18} />} onClick={add} loading={addSeries.isPending} disabled={!rootFolderId}
          >
            {confirmingAdd ? <Trans>Added</Trans> : <Trans>Add to library</Trans>}
          </Button>
        </Stack>
      ) : myRequest && (myRequest.status === 'Pending' || myRequest.status === 'Processing') ? (
        <>
          <PanelTitle order={2}><Trans>Requested</Trans></PanelTitle>
          <Callout tone="warn" role="alert" icon={IconClock} mt="md"><Trans>An admin decides where it lands and what gets downloaded.</Trans></Callout>
        </>
      ) : (
        <>
          <PanelTitle order={2}><Trans>Ask for this</Trans></PanelTitle>
          <Text size="xs" c="var(--ink-4)" mt={6} style={{ lineHeight: 1.55 }}>
            <Trans>
              You can't add series yourself. An admin decides where it lands and what gets
              downloaded.
            </Trans>
          </Text>
          {myRequest?.status === 'Rejected' && (
            <Callout tone="warn" role="alert" mt="sm">
              {resolutionNote ? (<Trans>Your last request was rejected: {resolutionNote}</Trans>) : (<Trans>Your last request was rejected.</Trans>)}
            </Callout>
          )}
          <RequestForm
            dense chapterStart={chapterStart} chapterEnd={chapterEnd} note={note} onChapterStart={setChapterStart}
            onChapterEnd={setChapterEnd} onNote={setNote} onSubmit={request} pending={createRequest.isPending}
          />
        </>
      )}
    </div>
  )
}

function latestRequestFor(requests: SeriesRequest[], providerId: string): SeriesRequest | undefined {
  const mine = requests.filter((r) => r.kind === 'NewSeries' && r.metadataProviderId === providerId)
  const newest = (rows: SeriesRequest[]) => rows.reduce<SeriesRequest | undefined>((best, r) => (best && best.id > r.id ? best : r), undefined)
  return newest(mine.filter((r) => r.status === 'Pending' || r.status === 'Processing')) ?? newest(mine)
}

function AnimeWatchedSwitch({ coveredTo, checked, onChange }:  { coveredTo: number; checked: boolean; onChange: (checked: boolean) => void }) {
  const { t } = useLingui()
  return (
    <Tooltip label={t`Ticks them off as soon as the chapter list arrives. Watched chapters don't count toward your reading stats.`} maw={260}>
      <Switch
        label={t`Mark ch. 1 to ${coveredTo} watched`} checked={checked} onChange={(e) => onChange(e.currentTarget.checked)}
        labelPosition="left" size="sm" styles={{ body: { justifyContent: 'space-between' } }}
      />
    </Tooltip>
  )
}
