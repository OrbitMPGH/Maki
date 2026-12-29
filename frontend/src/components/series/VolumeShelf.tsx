import { type CSSProperties, useMemo, useState } from 'react'
import { Link } from 'react-router-dom'
import { Skeleton } from '@mantine/core'
import { plural } from '@lingui/core/macro'
import { Trans, useLingui } from '@lingui/react/macro'
import type { SeriesDto } from '../../api/types'
import { useVolumeCovers } from '../../api/volumeCovers'
import { chapterRangeLabel, formatDecimal } from '../../format'
import {
  IconBook,
  IconBooks,
  IconDownload,
  IconEyeCheck,
  IconEyeOff,
  IconListCheck,
  IconMinus,
  IconPlus,
} from '../../lib/icons'
import { fadeInImage } from '../../lib/useImageReveal'
import { Menu } from '../ui/Menu'
import { type ChapterVolumeRowActions, LazyRowMenu, type PickedState, VolumeStrip } from './ChapterTableRows'
import { chapterLabel } from './chapterTable'
import { LightCheckbox } from './lightMantine'
import { type ShelfOf, type VolumeOnShelf, type VolumeState, volumesOnShelf } from './shelfVolumes'

export interface VolumeShelfProps extends ShelfOf {
  series: Pick<SeriesDto, 'id' | 'coverAccent'>
  canEditMetadata: boolean
  /** May download, and the series isn't archived. */
  canDownload: boolean
  /** Set in select mode: a press on a card then picks all of its chapters. */
  selected: ReadonlySet<number> | null
  actions: Pick<ChapterVolumeRowActions, 'applyReadState' | 'applyWanted' | 'download' | 'selectChapters' | 'togglePicks'>
  /** Opens the list at this chapter, the first of a volume. */
  onOpen: (chapterId: number) => void
}

/**
 * The Chapters tab as a shelf: a card for each volume with its own cover, what it holds and how far you
 * are. The numbers stand at once; the covers are asked for by the open shelf only and come when they come.
 */
export function VolumeShelf({
  series,
  chapters,
  descending,
  progress,
  queue,
  readTracking,
  nextChapterId,
  selected,
  ...card
}: VolumeShelfProps) {
  const covers = useVolumeCovers(series.id)
  const volumes = useMemo(
    () => volumesOnShelf({ chapters, descending, progress, queue, readTracking, nextChapterId }),
    [chapters, descending, progress, queue, readTracking, nextChapterId],
  )
  return (
    <ul
      className="volume-shelf"
      style={series.coverAccent ? ({ '--series-accent': series.coverAccent } as CSSProperties) : undefined}
    >
      {volumes.map((volume) => (
        <VolumeCard
          key={volume.key}
          volume={volume}
          cover={volume.volume === null ? undefined : covers?.[volume.volume]}
          readTracking={readTracking}
          picked={selected && pickedOf(volume.ids, selected)}
          {...card}
        />
      ))}
    </ul>
  )
}

function pickedOf(ids: readonly number[], selected: ReadonlySet<number>): PickedState {
  const count = ids.filter((id) => selected.has(id)).length
  return count === 0 ? 'none' : count === ids.length ? 'all' : 'some'
}

function VolumeCard({
  volume,
  cover,
  readTracking,
  canEditMetadata,
  canDownload,
  picked,
  actions,
  onOpen,
}: {
  volume: VolumeOnShelf
  cover: string | undefined
  picked: PickedState | null
} & Pick<VolumeShelfProps, 'readTracking' | 'canEditMetadata' | 'canDownload' | 'actions' | 'onOpen'>) {
  const { t } = useLingui()
  // Its number shows instead of a cover that can't be had.
  const [failed, setFailed] = useState<string>()
  const { volume: number, ids, open, missing, next, read } = volume
  const name = number === null ? t`Not in a volume yet` : t`Volume ${number}`
  const range = volume.from === null ? null : chapterRangeLabel(volume.from, volume.to ?? volume.from)
  const missingCount = missing.length
  const openLabel = open ? chapterLabel(open) : ''

  return (
    <li
      className="volume-card"
      data-next={(next && picked === null) || undefined}
      data-away={!volume.onDisk || undefined}
      data-picked={(picked !== null && picked !== 'none') || undefined}
    >
      <div className="volume-card-cover">
        <span className="volume-card-number" aria-hidden>
          {number === null ? <IconBooks size={40} /> : formatDecimal(number)}
        </span>
        {cover && cover !== failed && (
          <img {...fadeInImage} key={cover} src={cover} alt="" loading="lazy" decoding="async" onError={() => setFailed(cover)} />
        )}
        <button
          type="button"
          className="volume-card-open"
          aria-label={picked === null ? t`Show ${name} in the list` : t`Select ${name}`}
          aria-pressed={picked === null ? undefined : picked === 'some' ? 'mixed' : picked === 'all'}
          onClick={() => (picked === null ? onOpen(volume.chapters[0].id) : actions.togglePicks(ids))}
        />
        {picked !== null && (
          <span className="volume-card-pick" aria-hidden inert>
            <LightCheckbox checked={picked === 'all'} indeterminate={picked === 'some'} aria-label={name} onChange={() => {}} tabIndex={-1} />
          </span>
        )}
        {read && (
          <span className="volume-card-read" aria-hidden>
            <IconEyeCheck size={16} />
          </span>
        )}
        {open && picked === null && (
          <Link
            to={`/read/${open.id}`}
            className="volume-card-book"
            aria-label={t`Read ${name}, ${openLabel}`}
            data-tip={openLabel}
          >
            <IconBook size={18} />
          </Link>
        )}
      </div>
      <div className="volume-card-head">
        <span className="volume-card-name">{name}</span>
        {next && number !== null && (
          <span className="volume-card-next" aria-hidden>
            <Trans>Next</Trans>
          </span>
        )}
        <LazyRowMenu
          ariaLabel={t`Actions for ${name}`}
          sheetTitle={name}
          renderDropdown={() => (
            <>
              {readTracking && (
                <>
                  <Menu.Item leftSection={<IconEyeCheck size={16} />} onClick={() => actions.applyReadState(ids, 'read')}>
                    <Trans>Mark read</Trans>
                  </Menu.Item>
                  <Menu.Item leftSection={<IconEyeOff size={16} />} onClick={() => actions.applyReadState(ids, 'unread')}>
                    <Trans>Mark unread</Trans>
                  </Menu.Item>
                  <Menu.Divider />
                </>
              )}
              {canDownload && missingCount > 0 && (
                <Menu.Item leftSection={<IconDownload size={16} />} onClick={() => actions.download(missing)}>
                  <Trans>Download {missingCount} missing</Trans>
                </Menu.Item>
              )}
              {canEditMetadata && volume.wanted < ids.length && (
                <Menu.Item leftSection={<IconPlus size={16} />} onClick={() => actions.applyWanted(ids, true)}>
                  <Trans>Want</Trans>
                </Menu.Item>
              )}
              {canEditMetadata && volume.wanted > 0 && (
                <Menu.Item leftSection={<IconMinus size={16} />} onClick={() => actions.applyWanted(ids, false)}>
                  <Trans>Don't want</Trans>
                </Menu.Item>
              )}
              <Menu.Item leftSection={<IconListCheck size={16} />} onClick={() => actions.selectChapters(ids)}>
                <Trans>Select these chapters</Trans>
              </Menu.Item>
            </>
          )}
        />
      </div>
      <span className="volume-card-range">{range}</span>
      <VolumeStrip kinds={volume.strip} />
      <span className="volume-card-state" data-kind={volume.state.kind}>
        <StateLine state={volume.state} />
      </span>
    </li>
  )
}

function StateLine({ state }: { state: VolumeState }) {
  if (state.kind === 'next') {
    const next = chapterLabel({ ...state.chapter, volume: null, fileVolume: null })
    return <Trans>Next is {next}</Trans>
  }
  if (state.kind === 'read') return <Trans>Read</Trans>
  if (state.kind === 'notWanted') return <Trans>Not wanted</Trans>
  const { count } = state
  if (state.kind === 'failed') return <Trans>{count} failed</Trans>
  if (state.kind === 'queued') return <Trans>{count} queued</Trans>
  if (state.kind === 'missing') return <Trans>{count} missing</Trans>
  if (state.kind === 'removed') return <Trans>{count} removed</Trans>
  if (state.kind === 'fileMissing') return plural(count, { one: '# file missing', other: '# files missing' })
  return <Trans>{count} on disk</Trans>
}

/** The shelf's shape while the chapters load. */
export function VolumeShelfSkeleton() {
  return (
    <div className="volume-shelf" aria-hidden>
      {Array.from({ length: 7 }, (_, i) => (
        <div key={i} className="volume-card">
          <Skeleton className="volume-card-cover" />
          <Skeleton h={14} w="60%" mt={10} />
          <Skeleton h={12} w="40%" mt={8} />
        </div>
      ))}
    </div>
  )
}
