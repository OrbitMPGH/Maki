import { useCallback, useRef, useState } from 'react'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { Button } from '@mantine/core'
import { Link } from 'react-router-dom'
import { type RecommendationItem, type SeriesAfterPick, useRootFolders, useSeriesIdLookup } from '../../api/hooks'
import { STORY_RELATIONS, type StoryRelation } from '../../api/seriesStory'
import { SERIES_SOURCE } from '../../api/shortlist'
import { useAuth } from '../../auth/AuthProvider'
import { IconArchive, IconBook, IconFlag, IconPlus, IconSend } from '../../lib/icons'
import { LazyDiscoverDetailModal } from '../discover/LazyDiscoverDetailModal'
import { Panel } from '../ui/Panel'
import { PanelTitle } from '../ui/PanelTitle'
import { SeriesLine } from '../ui/SeriesLine'
import { giveRoomBack, makeRoom } from './makeRoom'

/** Under the tabs of a finished series: up to three to read after it, each with the one reason it is there. */
export function AfterThisPanel({
  picks,
  rising,
  onArchive,
  onDismiss,
}: {
  picks: SeriesAfterPick[]
  /** It joins a page that is already there. */
  rising?: boolean
  /** Left out when the finished series can't be archived by this reader. */
  onArchive?: () => void
  onDismiss: () => Promise<unknown>
}) {
  const { t, i18n } = useLingui()
  const { can } = useAuth()
  const { data: rootFolders } = useRootFolders()
  const seriesIdFor = useSeriesIdLookup()
  const [item, setItem] = useState<RecommendationItem | null>(null)
  const canAdd = can('AddSeries')
  const box = useRef<HTMLDivElement>(null)
  const [arrives] = useState(rising)
  const attach = useCallback(
    (el: HTMLDivElement | null) => {
      box.current = el
      if (arrives) makeRoom(el)
    },
    [arrives],
  )

  const reasonOf = ({ kind, item: { relationKind } }: SeriesAfterPick) => {
    if (kind === 'author') return t`Same author`
    if (kind === 'feel') return t`Closest in feel`
    const relation = STORY_RELATIONS[relationKind as StoryRelation] as (typeof STORY_RELATIONS)[StoryRelation] | undefined
    return relation ? i18n._(relation) : t`Same story`
  }

  return (
    <div ref={attach} className={rising ? 'after-this mv-rise' : 'after-this'}>
      <Panel>
        <div className="panel-title-row after-this-head">
          <PanelTitle order={2} icon={IconFlag}>
            <Trans>After this</Trans>
          </PanelTitle>
          <div className="after-this-actions">
            {onArchive && (
              <Button size="xs" variant="subtle" color="var(--neutral)" leftSection={<IconArchive size={16} />} onClick={onArchive}>
                <Trans context="series">Archive</Trans>
              </Button>
            )}
            <Button size="xs" variant="subtle" color="var(--neutral)" onClick={() => giveRoomBack(box.current, onDismiss)}>
              <Trans>Not now</Trans>
            </Button>
          </div>
        </div>
        <div className="after-this-picks">
          {picks.map((pick) => {
            const { title } = pick.item
            const seriesId = pick.seriesId ?? seriesIdFor(pick.item)
            return (
              <SeriesLine
                key={pick.item.providerId}
                size="lg"
                title={title}
                coverUrl={pick.item.thumbUrl ?? pick.item.coverUrl}
                seriesId={seriesId}
                onOpen={seriesId === null ? () => setItem(pick.item) : undefined}
                meta={[
                  reasonOf(pick),
                  pick.kind === 'story' && pick.item.year,
                  pick.item.totalChapters && <Plural key="chapters" value={pick.item.totalChapters} one="# chapter" other="# chapters" />,
                ]}
                metaLines={2}
                end={
                  seriesId === null ? (
                    <Button
                      size="xs"
                      variant="default"
                      leftSection={canAdd ? <IconPlus size={16} /> : <IconSend size={16} />}
                      aria-label={canAdd ? t`Add ${title}` : t`Request ${title}`}
                      onClick={() => setItem(pick.item)}
                    >
                      {canAdd ? <Trans>Add</Trans> : <Trans>Request</Trans>}
                    </Button>
                  ) : pick.chapterId !== null ? (
                    <Button
                      size="xs"
                      variant="default"
                      leftSection={<IconBook size={16} />}
                      aria-label={t`Read ${title}`}
                      component={Link}
                      to={`/read/${pick.chapterId}`}
                    >
                      {t({ message: 'Read', context: 'open to read' })}
                    </Button>
                  ) : (
                    <Button size="xs" variant="default" aria-label={t`Open ${title}`} component={Link} to={`/series/${seriesId}`}>
                      <Trans>Open</Trans>
                    </Button>
                  )
                }
              />
            )
          })}
        </div>
        <LazyDiscoverDetailModal
          item={item}
          feedbackContext={{ surface: 'related' }}
          inLibrarySeriesId={item ? seriesIdFor(item) : null}
          rootFolders={rootFolders}
          onClose={() => setItem(null)}
          savedFrom={SERIES_SOURCE}
        />
      </Panel>
    </div>
  )
}
