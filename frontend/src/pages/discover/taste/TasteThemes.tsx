import { useCallback, useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { Link } from 'react-router-dom'
import { Button, Group, Text, UnstyledButton } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { IconArrowsShuffle, IconCompass, IconStack } from '../../../lib/icons'
import type { RecommendationItem, TasteGroup, TasteMember, TasteSideLane } from '../../../api/hooks'
import { TYPE_LABELS } from '../../../components/CatalogueFilters'
import { useLabel } from '../../../i18n-context'
import { DiscoverRailRow, type OpenItem } from '../../../components/ui/DiscoverRail'
import { sectionSource } from '../../../api/shortlist'
import { Panel } from '../../../components/ui/Panel'
import { PanelTitle } from '../../../components/ui/PanelTitle'
import { formatPercent } from '../../../format'
import { coverSrcSet, smallCoverUrl } from '../../../lib/coverSrcSet'
import { SeriesLink, SeriesThumb } from '../../stats/SeriesLink'
import { fadeInImage } from '../../../lib/useImageReveal'

type Seed = { id: number; title: string | null }

function useCoherenceWord() { const { t } = useLingui(); return (coherence: number) => coherence >= 0.84 ? t`very alike` : coherence >= 0.76 ? null : t`loosely related` }

function ThemeRow({ group, maxShare, selected, controls, onSelect }:  { group: TasteGroup; maxShare: number; selected: boolean; controls: string; onSelect: () => void }) {
  const word = useCoherenceWord()(group.coherence)
  const seriesCount = plural(group.size, { one: '# series', other: '# series' })
  const width = maxShare > 0 ? Math.max(4, Math.min(100, (group.share / maxShare) * 100)) : 0
  return (
    <UnstyledButton className="taste-theme-row" aria-pressed={selected} aria-controls={controls} onClick={onSelect}>
      <span className="taste-theme-text">
        <span className="taste-theme-name">{group.label}</span>
        <span className="taste-theme-meta tnum"> {seriesCount} {word && <> · {word}</>} </span>
      </span>
      <span className="taste-theme-bar" aria-hidden> <b style={{ width: `${width}%` }} /> </span>
      <span className="taste-theme-pct tnum">{formatPercent(group.share)}</span>
    </UnstyledButton>
  )
}

function ThemeStage({ group, id, covered, onOpen, seriesIdFor, onRecommend }:  {
  group: TasteGroup; id: string; covered: number; onOpen: OpenItem; seriesIdFor: (item: RecommendationItem) => number | null;
  onRecommend: (group: TasteGroup) => void;
}) {
  const size = group.size
  const ofYours = plural(covered, {
    one: `${size} of your # series`,
    other: `${size} of your # series`,
  })
  return (
    <Panel id={id} className="taste-stage">
      <div className="taste-stage-head">
        <h3 className="taste-stage-title" aria-live="polite"> {group.label} </h3>
        <Text span className="taste-stage-meta tnum"> {ofYours} </Text>
        {group.seedIds.length > 0 && (
          <Button variant="default" size="compact-sm" leftSection={<IconCompass size={16} />} className="taste-stage-action" onClick={() => onRecommend(group)}>
            <Trans>More like this</Trans>
          </Button>
        )}
      </div>
      <div className="taste-stage-covers">
        {group.examples.map((m: TasteMember) => (
          <Link key={m.seriesId} to={`/series/${m.seriesId}`} className="cover-card">
            <div className="cover-poster">
              {m.coverUrl ? (<img {...fadeInImage} src={smallCoverUrl(m.coverUrl)} srcSet={coverSrcSet(m.coverUrl)} sizes="180px" alt="" loading="lazy" decoding="async" />) : (<div className="cover-placeholder" aria-hidden> {m.title} </div>)}
              <div className="cover-scrim" />
              <div className="cover-meta"> <span className="cover-title">{m.title}</span> </div>
            </div>
          </Link>
        ))}
      </div>
      {group.picks.length > 0 && (
        <>
          <PanelTitle order={4} className="taste-stage-sub">
            <Trans>More of this</Trans>{' '}
            <Text span size="sm" fw={400} c="var(--ink-4)"><Trans>not in your library</Trans></Text>
          </PanelTitle>
          <DiscoverRailRow items={group.picks} seriesIdFor={seriesIdFor} onOpen={onOpen} savedFrom={sectionSource('taste')} />
        </>
      )}
    </Panel>
  )
}

function useLaneName() {
  const { t } = useLingui()
  const renderLabel = useLabel()
  return (lane: TasteSideLane) => {
    const type = lane.type ? renderLabel(TYPE_LABELS[lane.type] ?? lane.type) : t`Series`
    if (lane.bucket === 'action') return t`Action ${type}`
    if (lane.bucket === 'romance') return t`Romance ${type}`
    return t`${type} outside action and romance`
  }
}

export function SideLanes({ lanes, onRecommendSeeds }: { lanes: TasteSideLane[]; onRecommendSeeds: (seeds: Seed[]) => void }) {
  const nameOf = useLaneName()
  return (
    <Panel p="md" className="taste-lanes">
      <PanelTitle icon={IconStack} className="taste-lanes-head"><Trans>Outside your core</Trans></PanelTitle>
      <div className="taste-lanes-row">
        {lanes.map((lane) => {
          const name = nameOf(lane)
          const { read, owned } = lane
          return (
            <div key={`${lane.type}:${lane.bucket}`} className="taste-lane">
              <span className="taste-lane-fan" aria-hidden>
                {lane.examples.map((m) => (
                  <span key={m.seriesId} className="taste-cover">{m.coverUrl && <img {...fadeInImage} src={smallCoverUrl(m.coverUrl)} alt="" loading="lazy" decoding="async" />}</span>
                ))}
              </span>
              <span className="taste-lane-text">
                <span className="taste-lane-name">{name}</span>
                <Text span size="xs" c="var(--ink-3)" className="tnum">
                  <Trans>
                    {read} read of {owned} owned
                  </Trans>
                </Text>
                <Button
                  variant="subtle" size="compact-xs" leftSection={<IconCompass size={13} />} className="taste-lane-action"
                  onClick={() => onRecommendSeeds(lane.seedIds.map((id) => ({ id, title: lane.examples.find((m) => m.mangaBakaId === id)?.title ?? null }))) }
                >
                  <Trans>More from these</Trans>
                </Button>
              </span>
            </div>
          )
        })}
      </div>
    </Panel>
  )
}

export function TasteThemes({ groups, covered, oddOneOut, sideLanes, onOpen, seriesIdFor, onRecommend, onRecommendSeeds }:  {
  groups: TasteGroup[]; covered: number; oddOneOut: TasteMember | null; sideLanes: TasteSideLane[]; onOpen: OpenItem;
  seriesIdFor: (item: RecommendationItem) => number | null; onRecommend: (group: TasteGroup) => void;
  onRecommendSeeds: (seeds: Seed[]) => void;
}) {
  const stageId = useId()
  const [selected, setSelected] = useState<string | null>(null)
  const ordered = useMemo(() => [...groups].sort((a, b) => b.share - a.share), [groups])
  const group = ordered.find((g) => g.label === selected) ?? ordered[0]
  const maxShare = Math.max(0, ...groups.map((g) => g.share))
  const listRef = useRef<HTMLDivElement>(null)
  const [more, setMore] = useState(false)
  const measure = useCallback(() => {
    const el = listRef.current
    if (el) setMore(el.scrollWidth - el.clientWidth - el.scrollLeft > 1)
  }, [])
  useLayoutEffect(measure, [measure, ordered.length])
  useEffect(() => {
    const el = listRef.current
    if (!el || typeof ResizeObserver === 'undefined') return
    const ro = new ResizeObserver(measure)
    ro.observe(el)
    return () => ro.disconnect()
  }, [measure])
  if (!group) return null
  return (
    <div className="taste-themes">
      <Panel p={0} ref={listRef} className="taste-theme-list" onScroll={measure} data-fade-end={more || undefined}>
        {ordered.map((g) => (<ThemeRow key={g.label} group={g} maxShare={maxShare} selected={g.label === group.label} controls={stageId} onSelect={() => setSelected(g.label)} />))}
      </Panel>
      <div className="taste-stage-col">
        <ThemeStage group={group} id={stageId} covered={covered} onOpen={onOpen} seriesIdFor={seriesIdFor} onRecommend={onRecommend} />
        {(oddOneOut || sideLanes.length > 0) && (
          <div className="taste-stage-foot">
            {oddOneOut && (
              <Panel p="md" className="taste-odd">
                <PanelTitle icon={IconArrowsShuffle} className="taste-lanes-head"><Trans>The odd one out</Trans></PanelTitle>
                <Group gap="sm" wrap="nowrap" align="center">
                  <SeriesThumb url={oddOneOut.coverUrl} alt={oddOneOut.title} large seriesId={oddOneOut.seriesId} />
                  <div className="taste-odd-text">
                    <Text size="sm" fw={600} lineClamp={2} className="taste-odd-title"><SeriesLink id={oddOneOut.seriesId} title={oddOneOut.title} /></Text>
                    <Text size="xs" c="var(--ink-3)"><Trans>Least like anything else you read</Trans></Text>
                    <Button
                      variant="subtle" size="compact-xs" leftSection={<IconCompass size={13} />} className="taste-lane-action"
                      onClick={() => onRecommendSeeds([{ id: oddOneOut.mangaBakaId, title: oddOneOut.title }])}
                    >
                      <Trans>More like it</Trans>
                    </Button>
                  </div>
                </Group>
              </Panel>
            )}
            {sideLanes.length > 0 && <SideLanes lanes={sideLanes} onRecommendSeeds={onRecommendSeeds} />}
          </div>
        )}
      </div>
    </div>
  )
}
