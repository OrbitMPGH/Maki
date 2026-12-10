import { errorText } from '../../api/errorText'
import { useEffect, useId, useMemo, useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { randomUUID } from '../../lib/uuid'
import {
  Button, Group, SegmentedControl, Stack, Switch, Text, Tooltip,
} from '@mantine/core'
import { Link } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import type {
  AnimeSignalCounts, AnimeSignalEntry, AnimeSignalRole, AnimeSignalsData, AnimeSignalStrength,
} from '../../api/animeSignals'
import { useAnimeSignals, useSetAnimeSignalsEnabled, useSetAnimeSignalsStrength } from '../../api/animeSignals'
import { useMutateSignalOverride, useSignalOverrides } from '../../api/recommendationFeedback'
import { formatDateTime, formatDecimal, formatFixedDecimal, formatPercent } from '../../format'
import type { AnimeGenrePull } from '../../api/animeSignals'
import { GENRE_LABELS } from '../../components/CatalogueFilters'
import { useLabel } from '../../i18n-context'
import { SeriesThumb } from '../stats/SeriesLink'
import { Callout } from '../../components/ui/Callout'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListError, listState } from '../../components/ui/ListState'
import { MetaList } from '../../components/ui/MetaList'
import { Panel } from '../../components/ui/Panel'
import { PanelTitle } from '../../components/ui/PanelTitle'
import { IconBan, IconBooks, IconDeviceTv, IconMinus, IconQuestionMark, IconThumbDown, IconThumbUp } from '../../lib/icons'
import { SignalStatus, type SignalStatusInfo } from './SignalStatus'
import { ScoreInlineMark } from '../../components/ui/ScoreInline'

export type RoleFilter = AnimeSignalRole | 'all'

/**
 * The last-synced line, shared by the Taste tab's summary and the Manage signals modal's Anime
 * tab: a running pass says how far it's gotten, otherwise it says when it last finished.
 */
export function AnimeSignalsStatusLine({ data }: { data: AnimeSignalsData }) {
  const { t } = useLingui()

  if (data.syncing) {
    if (data.progress) {
      const looked = data.progress.looked
      const total = data.progress.total
      return <Trans>Looking up {looked} of {total}</Trans>
    }
    return <Trans>Syncing…</Trans>
  }

  const synced = data.lastSyncAtUtc ? formatDateTime(data.lastSyncAtUtc) : ''

  return (
    <MetaList
      inline
      items={[
        data.lastSyncAtUtc ? t`Last synced ${synced}` : t`Not synced yet`,
        data.counts && (() => {
          const matched = data.counts.matched
          const total = data.counts.total
          const positive = data.counts.positive
          const avoided = data.counts.avoided
          const superseded = data.counts.superseded
          return (
            <Trans key="counts">
              {matched} of {total} matched, {positive} positive,{' '}
              {avoided} avoided, {superseded} already yours
            </Trans>
          )
        })(),
      ]}
    />
  )
}

/**
 * The roles a reader can filter the anime signal list by, with their counts, so the modal does not
 * duplicate the labels this section already defines.
 */
export function useAnimeRoleFilters(counts: AnimeSignalCounts | undefined) {
  const { t } = useLingui()
  const roles: { value: RoleFilter; label: string; count: number }[] = [
    { value: 'all', label: t`All`, count: counts?.total ?? 0 },
    { value: 'positive', label: t`Positive`, count: counts?.positive ?? 0 },
    { value: 'avoided', label: t`Avoided`, count: counts?.avoided ?? 0 },
    { value: 'neutral', label: t`Neutral`, count: counts?.neutral ?? 0 },
    { value: 'superseded', label: t`Already yours`, count: counts?.superseded ?? 0 },
    { value: 'unmatched', label: t`Unmatched`, count: counts?.unmatched ?? 0 },
  ]
  return roles
}

/**
 * Watched anime, from a connected AniList or MyAnimeList tracker, matched to catalogue manga and
 * used as extra recommendation seeds. Shown only when the capability is on; the section itself
 * still has to tell "no tracker connected" apart from "instance switch off", since both come back
 * as `capabilities.animeSignals === false` upstream but need different copy here. The full list
 * lives in the Manage signals modal's Anime tab; this panel only sets the dial.
 */
export function AnimeSignalsSection({ onOpenList }: { onOpenList: () => void }) {
  const { t } = useLingui()
  const signals = useAnimeSignals()
  const { data, error, refetch } = signals
  const phase = listState(signals)
  const setEnabled = useSetAnimeSignalsEnabled()
  const setStrength = useSetAnimeSignalsStrength()
  const [toggleError, setToggleError] = useState('')
  const strengthHintId = useId()

  // A finished sync can change which series have a finished-anime match, so the callout on the
  // series page and the Discover modal (and Home's rail) need fresh data once one completes.
  const queryClient = useQueryClient()
  const wasSyncing = useRef(false)
  useEffect(() => {
    const syncing = data?.syncing ?? false
    if (wasSyncing.current && !syncing) {
      void queryClient.invalidateQueries({ queryKey: ['anime-resume'] })
      void queryClient.invalidateQueries({ queryKey: ['recommendation-detail'] })
      void queryClient.invalidateQueries({ queryKey: ['home', 'from-anime'] })
    }
    wasSyncing.current = syncing
  }, [data?.syncing, queryClient])

  async function toggle(next: boolean) {
    setToggleError('')
    try { await setEnabled.mutateAsync(next) } catch (cause) { setToggleError(errorText(cause)) }
  }

  async function changeStrength(strength: AnimeSignalStrength) {
    setToggleError('')
    try {
      await setStrength.mutateAsync({ enabled: true, strength })
    } catch (cause) {
      setToggleError(errorText(cause))
    }
  }

  // A taste of what the list holds so the card is not two buttons on an empty band: the shows
  // that actually steer the ranking first, then whatever else is scored highest.
  const preview = useMemo(() => {
    const entries = data?.entries ?? []
    const weight = (role: AnimeSignalEntry['role']) => (role === 'positive' || role === 'avoided' ? 0 : 1)
    return [...entries]
      .sort((a, b) => weight(a.role) - weight(b.role) || (b.score ?? 0) - (a.score ?? 0))
      .slice(0, 5)
  }, [data])
  const total = data?.entries.length ?? 0

  // Nothing while pending: an instance with anime signals off returns no panel once loaded, so a
  // placeholder would only flash and shift the tab.
  if (!data) {
    if (phase === 'pending') return null
    return (
      <Panel>
        <Stack gap="sm">
          <PanelTitle icon={IconDeviceTv}><Trans>Anime you've watched</Trans></PanelTitle>
          {phase === 'error' ? (
            <ListError title={t`Couldn't load anime signals`} error={error} onRetry={refetch} />
          ) : (
            <EmptyState compact title={t`Not available offline`} />
          )}
        </Stack>
      </Panel>
    )
  }

  if (!data.instanceEnabled) return null

  const noTracker = data.services.length === 0

  return (
    <Panel>
      <Stack gap="sm">
        <Group justify="space-between" align="center" wrap="wrap">
          <div>
            <PanelTitle icon={IconDeviceTv}><Trans>Anime you've watched</Trans></PanelTitle>
            <Text size="sm" c="var(--ink-3)" maw={560} mt={4}>
              <Trans>
                A show you scored well nudges recommendations toward similar manga. A low score or
                a dropped show pushes them away. Finishing one can also suggest where to start
                reading its manga.
              </Trans>
            </Text>
          </div>
          <Switch
            checked={data.enabled} onChange={(event) => void toggle(event.currentTarget.checked)}
            disabled={setEnabled.isPending || noTracker}
            label={data.enabled ? t`On` : t`Off`}
          />
        </Group>

        {toggleError && <Callout tone="danger" role="alert">{toggleError}</Callout>}

        {noTracker && (
          <Text size="sm" c="var(--ink-3)">
            <Trans>
              Connect an AniList or MyAnimeList tracker to use this. <Link to="/scrobble">
                <Trans>Open tracker settings</Trans>
              </Link>
            </Trans>
          </Text>
        )}

        {data.enabled && !noTracker && (
          <Stack gap={4}>
            <Group justify="space-between" align="center" wrap="wrap">
              <AnimeSignalStrengthControl
                value={data.strength}
                topSeedWeight={data.strengths.find((s) => s.value === data.strength)?.topSeedWeight}
                pending={setStrength.isPending}
                hintId={strengthHintId}
                onChange={(next) => void changeStrength(next)}
              />
              <Group gap="xs">
                <Text size="xs" c="var(--ink-3)">
                  <AnimeSignalsStatusLine data={data} />
                </Text>
                <Button size="xs" variant="subtle" onClick={onOpenList}>
                  <Plural value={total} one="Show all #" other="Show all #" />
                </Button>
              </Group>
            </Group>
            {/* Its own line under the toolbar, so a long hint does not push the status to a new row. */}
            <AnimeSignalStrengthHint id={strengthHintId} value={data.strength} />
          </Stack>
        )}

        {data.enabled && !noTracker && data.pull && data.pull.length > 0 && <AnimePull pull={data.pull} />}

        {data.enabled && !noTracker && preview.length > 0 && (
          <Stack gap={0}>
            {preview.map((entry) => (
              <AnimeSignalRow key={entry.key} entry={entry} />
            ))}
          </Stack>
        )}
      </Stack>
    </Panel>
  )
}

/**
 * What the anime list adds to the profile: the genres the well-scored anime carry more of than the
 * manga read, as one sentence beside a dumbbell per genre (accent for the reading, the second chart
 * colour for the anime).
 */
function AnimePull({ pull }: { pull: AnimeGenrePull[] }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const lead = pull[0]
  const genre = renderLabel(GENRE_LABELS[lead.genre] ?? lead.genre)
  const animePct = formatPercent(lead.anime)
  const readPct = formatPercent(lead.read)
  const count = lead.animeCount
  return (
    <div className="taste-pull">
      <div className="taste-pull-lead">
        <Text size="sm" fw={600}>
          <Trans>
            The anime you scored well lean toward {genre}: {animePct} of them, against {readPct} of what
            you read.
          </Trans>
        </Text>
        <div className="taste-pull-key">
          <span>
            <i data-kind="read" aria-hidden />
            <Trans>What you read</Trans>
          </span>
          <span>
            <i data-kind="anime" aria-hidden />
            <Plural value={count} one="# anime you scored well" other="# anime you scored well" />
          </span>
        </div>
      </div>
      {pull.map((row) => {
        const name = renderLabel(GENRE_LABELS[row.genre] ?? row.genre)
        const read = formatPercent(row.read)
        const anime = formatPercent(row.anime)
        return (
          <div key={row.genre} className="taste-pull-row" role="img" aria-label={t`${name}: ${read} of your reading, ${anime} of the anime`}>
            <span className="taste-pull-name">{name}</span>
            <span className="taste-pull-track">
              <b style={{ left: `${row.read * 100}%`, width: `${(row.anime - row.read) * 100}%` }} />
              <i data-kind="read" style={{ left: `${row.read * 100}%` }} />
              <i data-kind="anime" style={{ left: `${row.anime * 100}%` }} />
            </span>
            <span className="taste-pull-values tnum">
              <span data-kind="read">{read}</span>
              <span data-kind="anime">{anime}</span>
            </span>
          </div>
        )
      })}
    </div>
  )
}

/**
 * How much authority a watched anime carries, as the three-step control the grids use for density.
 *
 * Three named steps rather than a continuous slider because the number underneath is not something
 * anybody can aim: the levels are 0.35, 0.5 and 1.0 of what rating the manga yourself would carry,
 * and a reader dragging to 0.62 would be expressing precision the signal does not have. The hint
 * line names the one number that is legible - what a 10/10 anime ends up seeding at, against the
 * 1.0 an unrated book on the shelf already gets.
 */
function AnimeSignalStrengthControl({
  value,
  topSeedWeight,
  pending,
  hintId,
  onChange,
}: {
  value: AnimeSignalStrength
  topSeedWeight: number | undefined
  pending: boolean
  /** The id of the `AnimeSignalStrengthHint` line that describes the control. */
  hintId: string
  onChange: (value: AnimeSignalStrength) => void
}) {
  const { t } = useLingui()

  const topSeed = topSeedWeight !== undefined ? formatFixedDecimal(topSeedWeight, 2) : ''

  const control = (
    <SegmentedControl
      aria-label={t`How much they count`}
      aria-describedby={hintId}
      size="xs"
      value={value}
      disabled={pending}
      onChange={(next) => onChange(next as AnimeSignalStrength)}
      data={[
        { value: 'subtle', label: t`Subtle` },
        { value: 'balanced', label: t`Balanced` },
        { value: 'full', label: t`Full` },
      ]}
    />
  )

  return (
    <Group gap="sm" wrap="wrap" align="center">
      <Text size="xs" fw={500}><Trans>How much they count</Trans></Text>
      {topSeedWeight !== undefined ? (
        <Tooltip
          label={<Trans>A 10/10 anime seeds at {topSeed}, against 1.00 for an unrated book on your shelf.</Trans>}
          multiline
          w={300}
        >
          {control}
        </Tooltip>
      ) : (
        control
      )}
    </Group>
  )
}

/** What the chosen strength does, printed for touch screens; it is also the control's description. */
function AnimeSignalStrengthHint({ id, value }: { id: string; value: AnimeSignalStrength }) {
  const { t } = useLingui()
  const hint = ((): string => {
    switch (value) {
      case 'subtle':
        return t`Barely nudges. A show you loved stays below a book you never rated.`
      case 'full':
        return t`A watched anime counts for as much as a manga you rated yourself.`
      default:
        return t`Half of what rating the manga would carry. A show you loved lends its genres and tags to your profile without out-voting a book you actually read.`
    }
  })()
  return (
    <Text id={id} size="xs" c="var(--ink-3)">
      {hint}
    </Text>
  )
}

export function AnimeSignalRow({ entry }: { entry: AnimeSignalEntry }) {
  const { t } = useLingui()
  const labelFor = (service: string) =>
    service === 'anilist' ? t`AniList` : service === 'mal' ? t`MyAnimeList` : service

  const statusLabel = ((): string => {
    switch (entry.status) {
      case 'Watching': return t`Watching`
      case 'Completed': return t`Completed`
      case 'OnHold': return t`On hold`
      case 'Dropped': return t`Dropped`
      case 'Planning': return t`Planning`
      default: return entry.status
    }
  })()

  const role = ((): SignalStatusInfo => {
    switch (entry.role) {
      case 'positive': return { icon: IconThumbUp, label: t`Positive`, color: 'var(--ok)' }
      case 'avoided': return { icon: IconThumbDown, label: t`Avoided`, color: 'var(--danger)' }
      case 'neutral': return { icon: IconMinus, label: t`Neutral`, color: 'var(--ink-2)' }
      case 'superseded':
        return entry.supersededBy === 'ignored'
          ? { icon: IconBan, label: t`Excluded`, color: 'var(--ink-2)' }
          : { icon: IconBooks, label: t`Already yours`, color: 'var(--brand-fg)' }
      default: return { icon: IconQuestionMark, label: t`Unmatched`, color: 'var(--ink-3)' }
    }
  })()

  // Why this row counts for nothing, said plainly. Without it a manga the reader rated themselves
  // sits in the list looking exactly like one that is steering recommendations.
  const supersededNote = ((): string | null => {
    switch (entry.supersededBy) {
      case 'library': return t`Already on your shelf, so your own reading counts instead`
      case 'feedback': return t`You rated this one yourself, so the anime is not counted again`
      case 'ignored': return t`You excluded this title from recommendations`
      default: return null
    }
  })()

  // One decimal only when averaging produced one: a show watched once still reads "★ 8".
  const score = entry.score === null
    ? null
    : formatDecimal(entry.score)

  const signal = useMutateSignalOverride()
  const { data: overrides } = useSignalOverrides()
  const [actionError, setActionError] = useState('')
  const mangaBakaId = entry.mangaBakaId

  async function setExcluded(ignoreAsSeed: boolean) {
    if (mangaBakaId === null) return
    setActionError('')
    try {
      await signal.mutateAsync({
        id: mangaBakaId, ignoreAsSeed, clientMutationId: randomUUID(),
        expectedRevision: overrides?.find((item) => item.mangaBakaId === mangaBakaId)?.revision ?? 0,
      })
    } catch (cause) {
      setActionError(errorText(cause))
    }
  }

  const showExclude = mangaBakaId !== null &&
    entry.supersededBy !== 'library' && entry.supersededBy !== 'feedback'

  return (
    <div className="signals-row">
      <SeriesThumb url={entry.mangaCoverUrl} alt={entry.mangaTitle ?? ''} large />
      <div className="signals-row-main">
        <Group gap={8} wrap="nowrap" style={{ minWidth: 0 }}>
          <Text size="sm" fw={600} c="var(--ink-hi)" truncate style={{ minWidth: 0 }}>{entry.title}</Text>
          {entry.animeCount > 1 && (
            <Text span size="sm" c="var(--ink-4)" className="tnum" style={{ flexShrink: 0 }}>
              <Plural value={entry.animeCount} one="# season" other="# seasons" />
            </Text>
          )}
        </Group>
        <Text size="sm" c="var(--ink-3)" truncate>
          {supersededNote ?? entry.mangaTitle ?? t`No manga match`}
        </Text>
      </div>
      <div className="signals-col signals-col-services">
        <Text size="sm" c="var(--ink-3)">
          <MetaList inline items={entry.services.map(labelFor)} />
        </Text>
      </div>
      <Text size="sm" c="var(--ink-2)" className="tnum signals-col signals-col-score">
        {score !== null ? (
          <ScoreInlineMark text={score} />
        ) : statusLabel}
      </Text>
      <div className="signals-col signals-col-role">
        <SignalStatus {...role} />
      </div>
      <div className="signals-col signals-col-action">
        {showExclude && entry.supersededBy === 'ignored' && (
          <Button size="xs" variant="subtle" loading={signal.isPending} onClick={() => void setExcluded(false)}>
            <Trans>Include</Trans>
          </Button>
        )}
        {showExclude && entry.supersededBy !== 'ignored' && (
          <Button
            size="xs" variant="subtle" color="var(--neutral)" loading={signal.isPending}
            onClick={() => void setExcluded(true)}
          >
            <Trans>Exclude</Trans>
          </Button>
        )}
        {actionError && <Text c="var(--danger)" size="xs">{actionError}</Text>}
      </div>
    </div>
  )
}
