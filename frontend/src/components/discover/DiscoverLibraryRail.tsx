import { useEffect, useEffectEvent, useLayoutEffect, useRef, useState, type RefObject } from 'react'
import { createPortal } from 'react-dom'
import { useNavigate } from 'react-router-dom'
import { useQueryClient } from '@tanstack/react-query'
import { Badge, Button, Group, SegmentedControl, Skeleton, Stack, Switch, Text } from '@mantine/core'
import { notifications } from '../../lib/toast'
import { IconArrowRight, IconBook, IconCheck, IconClock, IconEye, IconEyeOff, IconFolder, IconPlus, IconRanking } from '../../lib/icons'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_CSS, EASE_MOVE_CSS, MOVE, pacedMs } from '../../lib/motion'
import { rememberCoverFlight } from '../../lib/pageTransition'
import type { MangaBakaDetail, RecommendationItem } from '../../api/hooks'
import { useAskedFor, useCreateSeriesRequest, useSeriesRequests, type SeriesRequest } from '../../api/requests'
import { useAuth } from '../../auth/AuthProvider'
import { RequestForm } from '../RequestForm'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { useIncognitoOptions, type IncognitoMode } from '../ui/incognito'
import { useLabel } from '../../i18n-context'
import { INCOGNITO_HELP, MONITOR_HELP, MONITOR_OPTIONS, MONITOR_SHORT } from '../series/seriesActionLabels'
import { PanelTitle } from '../ui/PanelTitle'
import { DrillPanes } from '../ui/DrillPanes'
import { DrillBack, DrillChoices, DrillField, DrillRow, useDrillPages } from '../ui/DrillPanel'
import { formatBytes } from '../../format'
import { RestoreArchivedButton, useIsArchivedSeries } from './ArchivedRestore'
import { Callout } from '../ui/Callout'
import { Tooltip } from '../ui/Tooltip'
import { readLabel, useReadyChapter } from './followAdds'
import { JoinRequest } from './JoinRequest'
import type { AddToLibrary } from './useAddToLibrary'

/** The add card's pages: Folder, Incognito and Automation open from the first; Quality from Automation. */
type AddPage = 'main' | 'folder' | 'incognito' | 'automation' | 'quality'
const ADD_PARENTS: Record<AddPage, AddPage> = {
  main: 'main',
  folder: 'main',
  incognito: 'main',
  automation: 'main',
  quality: 'automation',
}
const INSTANCE_DEFAULT = 'default'

/**
 * What this modal can actually do with the series it is showing: add it, ask an admin for it, or
 * take you to the copy you already have. One panel with three faces rather than three layouts, so
 * the rail keeps its footprint whichever one you get.
 *
 * The add belongs to the modal (`useAddToLibrary`); this draws it, and owns the request. The modal
 * mounts it keyed by provider id, so opening a different card remounts it and a half-filled request
 * can't survive into another series.
 */
export function DiscoverLibraryRail({
  item,
  detail,
  add: flow,
  onClose,
  barSlot,
  onDeepChange,
  posterRef,
  barPosterRef,
}: {
  item: RecommendationItem
  /** Undefined until the detail request lands. */
  detail: MangaBakaDetail | undefined
  add: AddToLibrary
  onClose: () => void
  /** The modal's collapsed bar. When set, the panel's primary action is portalled into it too. */
  barSlot?: HTMLElement | null
  /** True while a page below the first is open, when the card hangs over the body below the band. */
  onDeepChange?: (deep: boolean) => void
  /** The modal's hero poster, measured before closing so cover flight starts from the modal art. */
  posterRef?: RefObject<HTMLImageElement | null>
  /** The sticky collapsed bar's mini poster, used when the hero poster has scrolled out of view. */
  barPosterRef?: RefObject<HTMLImageElement | null>
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const navigate = useNavigate()
  const { can } = useAuth()
  const incognitoOptions = useIncognitoOptions()
  const createRequest = useCreateSeriesRequest()
  const { canAdd, rootFolders, rootFolderId, upgradeProfiles, upgradeProfileId, incognito, animeResume, seriesId, addedSeriesId } = flow

  // Without AddSeries the same panel asks an admin for the title instead of adding it. The server
  // enforces both halves independently; this only decides which form to draw.
  const queryClient = useQueryClient()
  const { data: myRequests, isLoading: requestsLoading } = useSeriesRequests('all', !canAdd)
  const { data: askedFor, isLoading: askedLoading } = useAskedFor([item.providerId], !canAdd && seriesId == null)
  const asked = askedFor?.[item.providerId]
  /** Somebody asked for the series, and this person wants only some of its chapters. */
  const [ownRange, setOwnRange] = useState(false)

  const [chapterStart, setChapterStart] = useState<number | ''>('')
  const [chapterEnd, setChapterEnd] = useState<number | ''>('')
  const [note, setNote] = useState('')
  /** Holds a brief "Added" confirmation beat on the button before smoothly collapsing to "In your library". */
  const [confirmingAdd, setConfirmingAdd] = useState(false)
  const [seenAddedId, setSeenAddedId] = useState(addedSeriesId)
  if (seenAddedId !== addedSeriesId) {
    setSeenAddedId(addedSeriesId)
    setConfirmingAdd(addedSeriesId != null && !reduceMotion())
  }
  const prevHeightRef = useRef<number | null>(null)
  const panelRef = useRef<HTMLDivElement>(null)

  useEffect(() => {
    if (!confirmingAdd) return
    const timer = window.setTimeout(() => {
      prevHeightRef.current = panelRef.current?.offsetHeight ?? null
      setConfirmingAdd(false)
    }, 650)
    return () => window.clearTimeout(timer)
  }, [confirmingAdd])

  const showOwned = seriesId != null && !confirmingAdd
  // Its first chapter arrived while the window is open. The panel grows for the second button as it
  // shrank after the add, so it is measured before the button is there.
  const nowReady = useReadyChapter(seriesId)
  const [ready, setReady] = useState(nowReady)
  useEffect(() => {
    if (nowReady === ready) return
    if (showOwned) prevHeightRef.current = panelRef.current?.offsetHeight ?? null
    setReady(nowReady)
  }, [nowReady, ready, showOwned])
  const archived = useIsArchivedSeries(seriesId)
  const shownMonitorMode = flow.monitorMode
  const myRequest = latestRequestFor(
    [...(myRequests ?? []), ...(createRequest.data ? [createRequest.data] : [])],
    item.providerId,
  )
  const resolutionNote = myRequest?.resolutionNote
  const others = myRequest?.others ?? 0
  const title = detail?.title ?? item.title

  const goToLibrary = (fromBar = false) => {
    if (seriesId != null) {
      const coverEl = fromBar
        ? (barPosterRef?.current ?? posterRef?.current ?? null)
        : (posterRef?.current ?? barPosterRef?.current ?? null)
      rememberCoverFlight(seriesId, coverEl)
      onClose()
      navigate(`/series/${seriesId}`)
    }
  }

  const read = () => {
    if (!ready) return
    onClose()
    navigate(`/read/${ready.id}`)
  }

  /** Without a range it is for everything, which joins the request somebody else made for that. */
  const request = (range = true) => {
    createRequest.mutate(
      {
        kind: 'NewSeries',
        metadataProviderId: item.providerId,
        chapterStart: !range || chapterStart === '' ? null : chapterStart,
        chapterEnd: !range || chapterEnd === '' ? null : chapterEnd,
        note: note.trim() || null,
      },
      {
        onSuccess: () => {
          notifications.show({
            title: t`Requested ${title}`,
            message: t`An admin will see it on the Requests page.`,
            color: 'var(--ok)',
          })
        },
        // Most likely it was approved a moment ago: the panel then turns into the library's.
        onError: () => {
          void queryClient.invalidateQueries({ queryKey: ['requests'] })
          void queryClient.invalidateQueries({ queryKey: ['series'] })
        },
      },
    )
  }

  const pages = useDrillPages<AddPage>('main', ADD_PARENTS)
  const ownedContentRef = useRef<HTMLDivElement>(null)
  const deep = pages.depth > 0
  const pageBack = useEffectEvent(() => pages.back())
  const pageReset = useEffectEvent(() => pages.reset())

  // Smoothly collapse the 3-row add panel into the shorter "In your library" card after the beat.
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
      const hAnim = panel.animate([{ height: `${fromHeight}px` }, { height: `${toHeight}px` }], {
        duration,
        easing: EASE_MOVE_CSS,
      })
      const clearOverflow = () => panel.style.removeProperty('overflow')
      hAnim.finished.then(clearOverflow, clearOverflow)
      anims.push(hAnim)
    }
    const content = ownedContentRef.current
    if (content?.animate) {
      anims.push(
        content.animate(
          [
            { opacity: 0, offset: 0, easing: EASE_MOVE_CSS },
            { transform: `translateY(${MOVE.rise}px)`, offset: 0, easing: EASE_CSS },
            { opacity: 1, transform: 'none' },
          ],
          { duration: pacedMs(DUR.medium) },
        ),
      )
    }
    return () => {
      for (const a of anims) a.cancel()
      panel.style.removeProperty('overflow')
    }
  }, [showOwned, ready])

  // Layout, not passive: the modal has to know before the card starts growing, or it takes the first
  // frame of the new page's height for the band's.
  useLayoutEffect(() => {
    onDeepChange?.(deep)
  }, [deep, onDeepChange])
  useEffect(() => () => onDeepChange?.(false), [onDeepChange])

  // A deeper page hangs over the synopsis like a popover, so it leaves like one: Escape steps back a
  // page instead of closing the modal, and a press or focus anywhere else folds the card up.
  useEffect(() => {
    if (!deep) return
    const card = panelRef.current?.closest('.discover-action-card') ?? panelRef.current
    const outside = (e: Event) => {
      if (card && e.target instanceof Node && !card.contains(e.target)) pageReset()
    }
    const escape = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !e.defaultPrevented) pageBack()
    }
    document.addEventListener('pointerdown', outside, true)
    document.addEventListener('focusin', outside, true)
    window.addEventListener('keydown', escape)
    return () => {
      document.removeEventListener('pointerdown', outside, true)
      document.removeEventListener('focusin', outside, true)
      window.removeEventListener('keydown', escape)
    }
  }, [deep])
  const incognitoLabel = incognitoOptions.find((o) => o.value === incognito)?.label
  const profileName = upgradeProfiles?.find((p) => String(p.id) === upgradeProfileId)?.name
  const monitorShort = renderLabel(MONITOR_SHORT[shownMonitorMode] ?? shownMonitorMode)
  const automationValue = profileName ? t`${monitorShort}, ${profileName}` : monitorShort

  const add = () => void flow.add()

  // The bar repeats only a one-press action. A request needs its form, so it stays up in the card.
  const barAction =
    showOwned && ready ? (
      <Button size="sm" leftSection={<IconBook size={16} />} data-read={ready.id} onClick={read}>
        {readLabel(ready)}
      </Button>
    ) : showOwned ? (
      <Button size="sm" variant="light" rightSection={<IconArrowRight size={16} />} onClick={() => goToLibrary(true)}>
        {addedSeriesId != null ? <Trans>Go to series</Trans> : <Trans>View in library</Trans>}
      </Button>
    ) : confirmingAdd ? (
      <Button
        className="discover-bar-add"
        size="sm"
        color="var(--ok)"
        c="var(--ok-on)"
        leftSection={<IconCheck size={16} />}
        onClick={add}
      >
        <Trans>Added</Trans>
      </Button>
    ) : canAdd && rootFolders !== undefined && rootFolders.length > 0 ? (
      <Button
        className="discover-bar-add"
        size="sm"
        leftSection={<IconPlus size={16} />}
        onClick={add}
        loading={flow.adding}
        disabled={!rootFolderId}
      >
        <Trans>Add to library</Trans>
      </Button>
    ) : null

  return (
    <div className="discover-add-panel" ref={panelRef}>
      {barSlot && barAction && createPortal(barAction, barSlot)}
      {showOwned && archived ? (
        <>
          <Group gap="sm" justify="space-between" wrap="nowrap" className="panel-title-row">
            <PanelTitle order={2}>
              <Trans>In your library</Trans>
            </PanelTitle>
            <Badge color="var(--neutral)" variant="light">
              <Trans context="series">Archived</Trans>
            </Badge>
          </Group>
          <Stack gap="xs">
            <RestoreArchivedButton seriesId={seriesId} fullWidth />
            <Button
              fullWidth
              variant="default"
              rightSection={<IconArrowRight size={16} />}
              onClick={() => goToLibrary(false)}
            >
              <Trans>View series</Trans>
            </Button>
          </Stack>
        </>
      ) : showOwned ? (
        <div ref={ownedContentRef}>
          <PanelTitle order={2}>
            <Trans>In your library</Trans>
          </PanelTitle>
          {ready && (
            <Button fullWidth mb="xs" leftSection={<IconBook size={16} />} data-read={ready.id} onClick={read}>
              {readLabel(ready)}
            </Button>
          )}
          <Button
            fullWidth
            variant={ready ? 'default' : 'light'}
            rightSection={<IconArrowRight size={16} />}
            onClick={() => goToLibrary(false)}
          >
            {addedSeriesId != null ? <Trans>Go to series</Trans> : <Trans>View in library</Trans>}
          </Button>
        </div>
      ) : canAdd && !can('Admin') && rootFolders !== undefined && rootFolders.length === 0 ? (
        // AddSeries lets someone create a series, but only into a root folder they were granted
        // under Settings, Users. With no grant there is nothing to point the add at. Say so rather
        // than leaving a dead Select and a disabled button.
        <>
          <PanelTitle order={2}>
            <Trans>Add to library</Trans>
          </PanelTitle>
          <Callout tone="warn" role="alert">
            <Trans>
              You can add series, but no root folder has been granted to you yet. Ask an admin to
              grant you one, or to add this title.
            </Trans>
          </Callout>
        </>
      ) : canAdd && can('Admin') && rootFolders !== undefined && rootFolders.length === 0 ? (
        <>
          <PanelTitle order={2}>
            <Trans>Add to library</Trans>
          </PanelTitle>
          <Callout
            tone="warn"
            role="alert"
            actions={
              <Button
                size="xs"
                variant="default"
                onClick={() => {
                  onClose()
                  navigate('/settings?tab=library&s=root-folders')
                }}
              >
                <Trans>Open library settings</Trans>
              </Button>
            }
          >
            <Trans>There is no root folder to add series to yet. Add one in Settings, Library.</Trans>
          </Callout>
        </>
      ) : canAdd ? (
        // A drill panel like the series menu's: the settings people check on every add (where it
        // goes, whether it stays private) are rows on the first page, and the ones usually left
        // alone (monitoring, the quality profile) sit one level down under Automation.
        <Stack gap={0}>
          <div className="discover-add-pages">
            <DrillPanes page={pages.page} depth={pages.depth} bleed={6}>
              {pages.page === 'main' && (
                <>
                  <DrillRow
                    ref={pages.rowRef('folder')}
                    icon={IconFolder}
                    label={<Trans>Folder</Trans>}
                    value={rootFolders?.find((f) => String(f.id) === rootFolderId)?.path}
                    onClick={() => pages.open('folder')}
                  />
                  <DrillRow
                    ref={pages.rowRef('incognito')}
                    icon={IconEyeOff}
                    label={<Trans>Incognito</Trans>}
                    value={incognitoLabel}
                    onClick={() => pages.open('incognito')}
                  />
                  <DrillRow
                    ref={pages.rowRef('automation')}
                    icon={IconEye}
                    label={<Trans>Automation</Trans>}
                    value={automationValue}
                    onClick={() => pages.open('automation')}
                  />
                  {animeResume && (
                    <div className="discover-add-switch">
                      <AnimeWatchedSwitch
                        coveredTo={animeResume.coveredTo}
                        checked={flow.markAnimeWatched}
                        onChange={flow.setMarkAnimeWatched}
                      />
                    </div>
                  )}
                </>
              )}
              {pages.page === 'folder' && (
                <>
                  <DrillBack ref={pages.backRef} title={<Trans>Folder</Trans>} onBack={pages.back} />
                  <div className="drill-scroll">
                    <DrillChoices
                      label={t`Folder`}
                      value={rootFolderId ?? ''}
                      options={(rootFolders ?? []).map((f) => {
                        const free = formatBytes(f.freeSpace)
                        return {
                          value: String(f.id),
                          label: f.path,
                          hint: !f.accessible
                            ? t`Not reachable right now`
                            : f.freeSpace != null
                              ? t`${free} free`
                              : undefined,
                        }
                      })}
                      onPick={(value) => {
                        flow.setRootFolderId(value)
                        pages.back()
                      }}
                    />
                  </div>
                </>
              )}
              {pages.page === 'incognito' && (
                <>
                  <DrillBack ref={pages.backRef} title={<Trans>Incognito</Trans>} onBack={pages.back} />
                  <DrillChoices
                    label={t`Incognito`}
                    value={incognito}
                    options={incognitoOptions.map(({ value, label }) => ({
                      value,
                      label,
                      hint: INCOGNITO_HELP[value] && renderLabel(INCOGNITO_HELP[value]),
                    }))}
                    onPick={(value) => {
                      flow.setIncognito(value as IncognitoMode)
                      pages.back()
                    }}
                  />
                  {/* Said where the choice is made, so a pre-filled mode is not a mystery. */}
                  {flow.incognitoByRule && (
                    <Text size="xs" c="var(--ink-3)" px={10} pt={4} pb={6}>
                      <Trans>Picked by your content rating rule in Settings.</Trans>
                    </Text>
                  )}
                </>
              )}
              {pages.page === 'automation' && (
                <>
                  <DrillBack ref={pages.backRef} title={<Trans>Automation</Trans>} onBack={pages.back} />
                  <DrillField
                    icon={IconEye}
                    title={<Trans>Monitor</Trans>}
                    help={MONITOR_HELP[shownMonitorMode] && renderLabel(MONITOR_HELP[shownMonitorMode])}
                  >
                    <SegmentedControl
                      aria-label={t`Monitor`}
                      fullWidth
                      size="xs"
                      value={shownMonitorMode}
                      onChange={flow.setMonitorMode}
                      data={MONITOR_OPTIONS.map(({ value }) => ({ value, label: renderLabel(MONITOR_SHORT[value]) }))}
                    />
                  </DrillField>
                  <DrillRow
                    ref={pages.rowRef('quality')}
                    icon={IconRanking}
                    label={<Trans>Quality profile</Trans>}
                    value={profileName ?? t`Instance default`}
                    onClick={() => pages.open('quality')}
                  />
                </>
              )}
              {pages.page === 'quality' && (
                <>
                  <DrillBack ref={pages.backRef} title={<Trans>Quality profile</Trans>} onBack={pages.back} />
                  <div className="drill-scroll">
                    <DrillChoices
                      label={t`Quality profile`}
                      value={upgradeProfileId ?? INSTANCE_DEFAULT}
                      options={[
                        {
                          value: INSTANCE_DEFAULT,
                          label: t`Instance default`,
                          hint: t`Follows the default profile set in Settings.`,
                        },
                        ...(upgradeProfiles ?? []).map((p) => ({
                          value: String(p.id),
                          label: p.name,
                          hint: p.description ?? undefined,
                        })),
                      ]}
                      onPick={(value) => {
                        flow.setUpgradeProfileId(value === INSTANCE_DEFAULT ? null : value)
                        pages.back()
                      }}
                    />
                  </div>
                </>
              )}
            </DrillPanes>
          </div>
          <Button
            fullWidth
            mt="sm"
            size="md"
            color={confirmingAdd ? 'var(--ok)' : undefined}
            c={confirmingAdd ? 'var(--ok-on)' : undefined}
            leftSection={confirmingAdd ? <IconCheck size={18} /> : <IconPlus size={18} />}
            onClick={add}
            loading={flow.adding}
            disabled={!rootFolderId}
          >
            {confirmingAdd ? <Trans>Added</Trans> : <Trans>Add to library</Trans>}
          </Button>
        </Stack>
      ) : myRequest && (myRequest.status === 'Pending' || myRequest.status === 'Processing') ? (
        <>
          <PanelTitle order={2}>
            <Trans>Requested</Trans>
          </PanelTitle>
          <Callout tone="warn" role="alert" icon={IconClock}>
            <Trans>An admin decides where it lands and what gets downloaded.</Trans>
          </Callout>
          {others > 0 && (
            <Text size="xs" c="var(--ink-3)" mt="xs">
              <Plural value={others} one="You and # other" other="You and # others" />
            </Text>
          )}
        </>
      ) : requestsLoading || askedLoading ? (
        // Which of the two forms it will be is not known yet.
        <Stack gap="sm" aria-hidden className="delayed-fallback">
          <Skeleton h={18} w="70%" />
          <Skeleton h={12} />
          <Skeleton h={60} />
          <Skeleton h={36} />
        </Stack>
      ) : asked && !ownRange ? (
        <JoinRequest
          asked={asked}
          note={note}
          onNote={setNote}
          onJoin={() => request(false)}
          onOther={() => setOwnRange(true)}
          pending={createRequest.isPending}
        />
      ) : (
        <>
          <PanelTitle order={2}>
            <Trans>Ask for this</Trans>
          </PanelTitle>
          <Text size="xs" c="var(--ink-4)" className="panel-title-note" style={{ lineHeight: 1.55 }}>
            <Trans>
              You can't add series yourself. An admin decides where it lands and what gets
              downloaded.
            </Trans>
          </Text>
          {myRequest?.status === 'Rejected' && (
            <Callout tone="warn" role="alert" mt="sm">
              {resolutionNote ? (
                <Trans>Your last request was rejected: {resolutionNote}</Trans>
              ) : (
                <Trans>Your last request was rejected.</Trans>
              )}
            </Callout>
          )}
          <RequestForm
            dense
            chapterStart={chapterStart}
            chapterEnd={chapterEnd}
            note={note}
            onChapterStart={setChapterStart}
            onChapterEnd={setChapterEnd}
            onNote={setNote}
            onSubmit={() => request()}
            pending={createRequest.isPending}
          />
          {asked && (
            <Button fullWidth mt={4} size="xs" variant="subtle" onClick={() => setOwnRange(false)}>
              <Trans>Back</Trans>
            </Button>
          )}
        </>
      )}
    </div>
  )
}

/**
 * The caller's newest new-series request for a title. One still awaiting an answer outranks a newer
 * rejected one, since that is the row that blocks filing another.
 */
function latestRequestFor(requests: SeriesRequest[], providerId: string): SeriesRequest | undefined {
  const mine = requests.filter((r) => r.kind === 'NewSeries' && r.metadataProviderId === providerId)
  const newest = (rows: SeriesRequest[]) =>
    rows.reduce<SeriesRequest | undefined>((best, r) => (best && best.id > r.id ? best : r), undefined)
  return newest(mine.filter((r) => r.status === 'Pending' || r.status === 'Processing')) ?? newest(mine)
}

function AnimeWatchedSwitch({
  coveredTo,
  checked,
  onChange,
}: {
  coveredTo: number
  checked: boolean
  onChange: (checked: boolean) => void
}) {
  const { t } = useLingui()
  return (
    <Tooltip
      label={t`Ticks them off as soon as the chapter list arrives. Watched chapters don't count toward your reading stats.`}
      maw={260}
    >
      <Switch
        label={t`Mark ch. 1 to ${coveredTo} watched`}
        checked={checked}
        onChange={(e) => onChange(e.currentTarget.checked)}
        labelPosition="left"
        size="sm"
        styles={{ body: { justifyContent: 'space-between' } }}
      />
    </Tooltip>
  )
}
