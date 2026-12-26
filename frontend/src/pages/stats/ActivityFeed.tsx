import { useMemo, useState } from 'react'
import { Button, Group, Text, ThemeIcon } from '@mantine/core'
import {
  IconChecks,
  IconBan,
  IconPlus,
  IconTrash,
  type Icon,
} from '../../lib/icons'
import { Trans, Plural, useLingui } from '@lingui/react/macro'
import { msg, plural, t as now } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { useRootFolders, type ActivityStats, type RecommendationItem } from '../../api/hooks'
import { LazyDiscoverDetailModal as DiscoverDetailModal } from '../../components/discover/LazyDiscoverDetailModal'
import { Panel } from '../../components/ui/Panel'
import { formatDate } from '../../format'
import { useLabel } from '../../i18n-context'
import { SeriesLink, SeriesThumb } from './SeriesLink'
import { MetaList } from '../../components/ui/MetaList'

const PAGE = 20

type FeedKind = 'finished' | 'added' | 'removed' | 'dropped'

interface FeedEntry {
  kind: FeedKind
  seriesId: number | null
  providerId: string | null
  title: string
  coverUrl: string | null
  at: string
  note?: string
}

function detailItem(entry: FeedEntry): RecommendationItem {
  return {
    providerId: entry.providerId!,
    title: entry.title,
    coverUrl: entry.coverUrl,
    thumbUrl: entry.coverUrl,
    thumbUrlHiDpi: entry.coverUrl,
    year: null,
    description: null,
    status: '',
    rating: null,
    totalChapters: null,
    matchedGenres: [],
    matchedTags: [],
    authorMatch: false,
    relationKind: null,
    relatedToTitle: null,
    becauseOfTitle: null,
  }
}

const KIND: Record<FeedKind, { label: MessageDescriptor; icon: Icon; color: string }> = {
  finished: { label: msg`Finished`, icon: IconChecks, color: 'var(--ok)' },
  added: { label: msg`Added`, icon: IconPlus, color: 'var(--brand)' },
  removed: { label: msg`Removed`, icon: IconTrash, color: 'var(--danger)' },
  dropped: { label: msg`Dropped`, icon: IconBan, color: 'var(--neutral)' },
}

/**
 * Collapses a series' add/remove churn to its net outcome.
 *
 * Removing and re-adding a series (by accident, or to force a re-scan) writes a real event every
 * time, and a series fiddled with a few times otherwise fills the whole feed with itself. Shows the
 * last thing that happened to it, dated to that event, with a count of the round trips.
 *
 * Display only: the events themselves are untouched and the headline tiles still count every one.
 * Keyed on seriesId when there is one, since a series removed and re-added shares an id only after
 * adoption has run; the title is what ties the halves together otherwise.
 */
function collapseChurn(entries: FeedEntry[]): FeedEntry[] {
  const bySeries = new Map<string, FeedEntry[]>()
  for (const e of entries) {
    const key = e.seriesId !== null ? `s${e.seriesId}` : `t${e.title.toLowerCase()}`
    const bucket = bySeries.get(key)
    if (bucket) {
      bucket.push(e)
    } else {
      bySeries.set(key, [e])
    }
  }

  const out: FeedEntry[] = []
  for (const group of bySeries.values()) {
    if (group.length === 1) {
      out.push(group[0])
      continue
    }

    const ordered = [...group].sort((a, b) => a.at.localeCompare(b.at))
    const latest = ordered[ordered.length - 1]
    // A re-add is an add that follows a removal; an add then a remove has not been re-added.
    let cycles = 0
    let removedSince = false
    for (const e of ordered) {
      if (e.kind === 'removed') removedSince = true
      else if (e.kind === 'added' && removedSince) {
        cycles++
        removedSince = false
      }
    }
    out.push({
      ...latest,
      note: cycles > 0 ? plural(cycles, { one: 're-added #×', other: 're-added #×' }) : undefined,
    })
  }

  return out
}

/**
 * Everything that happened to the library in the window, in one chronological list.
 *
 * Replaces four separate cards. They each went empty independently, so a quiet month left a row of
 * headed boxes saying nothing, and a busy one buried the order things actually happened in.
 * `finishedOnly` starts with just the finished series, for the figure that counts them.
 */
export function ActivityFeed({ stats, finishedOnly = false }: { stats: ActivityStats; finishedOnly?: boolean }) {
  const { i18n } = useLingui()
  const renderLabel = useLabel()
  const [view, setView] = useState<'first' | 'all' | 'finished'>(finishedOnly ? 'finished' : 'first')
  const [selectedRemoved, setSelectedRemoved] = useState<RecommendationItem | null>(null)
  const { data: rootFolders } = useRootFolders()

  const entries = useMemo<FeedEntry[]>(() => {
    const lifecycle = collapseChurn([
      ...stats.added.map((e) => ({ kind: 'added' as const, ...e })),
      ...stats.removed.map((e) => ({ kind: 'removed' as const, ...e })),
    ])

    const all: FeedEntry[] = [
      ...lifecycle,
      ...stats.finished.map((e) => ({ kind: 'finished' as const, ...e })),
      ...stats.dropped.map((d) => {
        const { maxChapter } = d
        return {
          kind: 'dropped' as const,
          seriesId: d.seriesId,
          providerId: null,
          title: d.title,
          coverUrl: d.coverUrl,
          at: d.droppedAt,
          note: maxChapter > 0 ? now`ch ${maxChapter}` : undefined,
        }
      }),
    ]
    return all.sort((a, b) => b.at.localeCompare(a.at))
    // The note field is rendered text (a pluralised re-added count or a translated chapter label):
    // without i18n.locale here, a language switch would leave it in the previous language until
    // stats changed too.
  }, [stats, i18n.locale])

  if (entries.length === 0) {
    return null
  }

  const shown =
    view === 'all'
      ? entries
      : view === 'finished'
        ? entries.filter((e) => e.kind === 'finished')
        : entries.slice(0, PAGE)

  return (
    <Panel p="md">
      <div className="stats-feed">
        {shown.map((e, i) => {
          const kind = KIND[e.kind]
          const KindIcon = kind.icon
          return (
            <Group key={`${e.kind}-${e.title}-${i}`} className="stats-feed-row" gap={10} wrap="nowrap" py={6}>
              <ThemeIcon
                size={26}
                radius="md"
                variant="light"
                style={{ color: kind.color, background: `color-mix(in srgb, ${kind.color} 14%, transparent)` }}
              >
                <KindIcon size={16} />
              </ThemeIcon>
              <SeriesThumb url={e.coverUrl} alt={e.title} seriesId={e.seriesId} />
              <div style={{ flex: 1, minWidth: 0 }}>
                <Text size="sm" truncate>
                  <SeriesLink
                    id={e.seriesId}
                    title={e.title}
                    onOpen={
                      e.kind === 'removed' && e.providerId !== null
                        ? () => setSelectedRemoved(detailItem(e))
                        : undefined
                    }
                  />
                </Text>
                <Text component="div" size="xs" c="var(--ink-3)">
                  <MetaList items={[renderLabel(kind.label), e.note]} />
                </Text>
              </div>
              <Text size="xs" c="var(--ink-3)" style={{ flexShrink: 0 }}>
                {formatDate(e.at)}
              </Text>
            </Group>
          )
        })}
      </div>
      {(entries.length > PAGE || shown.length < entries.length) && (
        <Button
          variant="subtle"
          size="compact-xs"
          mt="sm"
          onClick={() => setView(view === 'all' ? 'first' : 'all')}
        >
          {view === 'all' ? (
            <Trans>Show less</Trans>
          ) : (
            <Plural value={entries.length} one="Show all #" other="Show all #" />
          )}
        </Button>
      )}
      <DiscoverDetailModal
        item={selectedRemoved}
        inLibrarySeriesId={null}
        rootFolders={rootFolders}
        onClose={() => setSelectedRemoved(null)}
      />
    </Panel>
  )
}
