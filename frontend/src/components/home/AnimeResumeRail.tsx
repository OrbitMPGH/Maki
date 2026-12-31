import { memo, useRef, useState } from 'react'
import { LazyOverlay } from '../LazyOverlay'
import { Link } from 'react-router-dom'
import { Button, Skeleton } from '@mantine/core'
import { IconBook, IconClock, IconDeviceTv, IconEyeOff, IconPlus } from '../../lib/icons'
import { useDismissFromAnimeRail, useHomeFromAnimeAll, type HomeAnimeResumeItem } from '../../api/animeResume'
import { errorText } from '../../api/errorText'
import { notifications } from '../../lib/toast'
import type { RecommendationItem } from '../../api/hooks'
import { plural, t as now } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { EmptyState } from '../ui/EmptyState'
import { Menu } from '../ui/Menu'
import { Modal } from '../ui/Modal'
import { ModalFooter, ModalHeading } from '../ui/ModalShell'
import { MODAL_SIZE } from '../ui/modalSizes'
import { OverflowButton } from '../ui/OverflowButton'
import { Reflow } from '../ui/Reflow'
import { Thumb } from '../ui/Thumb'
import { chapterLabel, serverChapterLabel } from '../../format'
import { forget, willLeave, willReturn } from '../../lib/reflow'

/** How many tickets Home shows: two rows of three. A phone draws the first three (theme.css). */
const SHOWN = 6

/**
 * Series whose anime the reader finished and the manga hasn't caught up to, as tickets: how far the
 * anime got, what is left to read, and a button for the first chapter after it.
 *
 * A ticket with no library copy opens the Discover modal instead, whose Add can tick the anime's
 * chapters off in the same step.
 */
export function AnimeResumeRail({
  items,
  onOpen,
}: {
  items: HomeAnimeResumeItem[]
  onOpen: (item: RecommendationItem) => void
}) {
  return <AnimeTickets items={items.slice(0, SHOWN)} onOpen={onOpen} few />
}

function AnimeTickets({
  items,
  onOpen,
  few,
}: {
  items: HomeAnimeResumeItem[]
  onOpen: (item: RecommendationItem) => void
  few?: boolean
}) {
  const gridRef = useRef<HTMLDivElement>(null)
  return (
    <div ref={gridRef} className="anime-tickets" data-few={few || undefined}>
      <Reflow within={gridRef} kind="card">
        {items.map((item) => (
          <AnimeTicket key={item.mangaBakaId} item={item} onOpen={onOpen} />
        ))}
      </Reflow>
    </div>
  )
}

/** The section's shape while it loads. */
export function AnimeTicketsSkeleton({ heading = true, count = SHOWN }: { heading?: boolean; count?: number }) {
  return (
    <div aria-hidden>
      {heading && (
        <div className="section-header">
          <span className="section-header-lead">
            <Skeleton h={21} w={21} radius="var(--radius-pill)" />
            <Skeleton h={18} w={210} />
          </span>
          <span className="section-header-rule" />
        </div>
      )}
      <div className="anime-tickets" data-few={heading || undefined}>
        {Array.from({ length: count }, (_, i) => (
          <div key={i} className="anime-ticket">
            <Skeleton w={84} h={126} radius="var(--radius-thumb)" />
            <div className="anime-ticket-body">
              <Skeleton h={16} w="70%" />
              <Skeleton h={12} w="50%" />
              <Skeleton h={8} radius="var(--radius-pill)" />
              <Skeleton h={30} w={92} ms="auto" radius="var(--radius-control)" />
            </div>
          </div>
        ))}
      </div>
    </div>
  )
}

/** The section's "Show all": every series it matches, as the same tickets. */
export function AnimeResumeExpandModal({
  opened,
  onClose,
  onOpen,
}: {
  opened: boolean
  onClose: () => void
  onOpen: (item: RecommendationItem) => void
}) {
  const { t } = useLingui()
  const { data, isLoading, isError, refetch } = useHomeFromAnimeAll(opened)
  const items = data?.items

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      size={MODAL_SIZE.xwide}
      title={
        <span className="modal-heading-row">
          <IconDeviceTv size={16} className="panel-title-icon" aria-hidden />
          <ModalHeading title={<Trans>Continue from the anime</Trans>} />
        </span>
      }
    >
      {isError ? (
        <EmptyState title={t`Couldn't load this rail`} actionLabel={t`Retry`} onAction={() => void refetch()} />
      ) : isLoading || !items ? (
        <AnimeTicketsSkeleton heading={false} count={12} />
      ) : (
        <AnimeTickets items={items} onOpen={onOpen} />
      )}
      <ModalFooter
        status={!isError && !!items?.length && <Plural value={items.length} one="# title" other="# titles" />}
      >
        <Button variant="default" onClick={onClose}>
          <Trans>Close</Trans>
        </Button>
      </ModalFooter>
    </Modal>
  )
}

/**
 * Takes a card off the rail: until a newly watched season moves the frontier (another season is
 * coming and the reader would rather watch it first), or for good (they liked the anime and have
 * no interest in the manga).
 */
function AnimeResumeCardMenu({ item }: { item: HomeAnimeResumeItem }) {
  const { t } = useLingui()
  const [open, setOpen] = useState(false)
  const buttonRef = useRef<HTMLButtonElement>(null)
  const closedByPress = useRef(false)
  const { seriesTitle } = item

  const close = () => {
    setOpen(false)
    setTimeout(() => {
      const active = document.activeElement
      if (!active || active === document.body) buttonRef.current?.focus()
    })
  }

  return (
    <span className="anime-ticket-menu">
      <OverflowButton
        ref={buttonRef}
        size={28}
        aria-label={t`More options for ${seriesTitle}`}
        aria-haspopup="menu"
        aria-expanded={open}
        data-expanded={open || undefined}
        onPointerDown={() => {
          closedByPress.current = open
        }}
        onClick={() => {
          if (closedByPress.current) {
            closedByPress.current = false
            return
          }
          setOpen(true)
        }}
      />
      <LazyOverlay open={open}>
        {(committed, onExited) => (
          <AnimeResumeCardMenuDropdown item={item} opened={committed && open} onExited={onExited} onClose={close} />
        )}
      </LazyOverlay>
    </span>
  )
}

function AnimeResumeCardMenuDropdown({
  item,
  opened,
  onExited,
  onClose,
}: {
  item: HomeAnimeResumeItem
  opened: boolean
  onExited: () => void
  onClose: () => void
}) {
  const { t } = useLingui()
  const dismiss = useDismissFromAnimeRail()
  const { mangaBakaId, seriesTitle, coveredTo } = item
  const listed = `title:${mangaBakaId}`

  // mutateAsync for the same reason as ReadingCardMenu: the optimistic update unmounts this card.
  const remove = async (untilNewSeason: boolean) => {
    willLeave(listed)
    try {
      await dismiss.mutateAsync({ mangaBakaId, coveredTo: untilNewSeason ? coveredTo : null })
    } catch (error) {
      forget(listed)
      const reason = errorText(error)
      notifications.show({ color: 'var(--danger)', message: t`Could not remove ${seriesTitle}: ${reason}` })
      return
    }
    notifications.undo({
      autoClose: 8000,
      name: seriesTitle,
      cover: item.coverUrl,
      did: untilNewSeason ? t`Hidden until you finish a new season` : t`Won't be suggested here again`,
      join: untilNewSeason
        ? {
            action: 'anime-resume-hide',
            did: (count) => plural(count, { one: '# hidden until a new season', other: '# hidden until a new season' }),
          }
        : {
            action: 'anime-resume-remove',
            did: (count) => plural(count, { one: '# no longer suggested', other: '# no longer suggested' }),
          },
      onUndo: () => {
        willReturn(listed)
        return dismiss.mutateAsync({ mangaBakaId, restore: true })
      },
    })
  }

  return (
    <Menu
      sheetTitle={seriesTitle}
      opened={opened}
      onChange={(next) => !next && onClose()}
      onExitTransitionEnd={onExited}
      withinPortal
      position="bottom-end"
      shadow="md"
    >
      <Menu.Target>
        <span className="anime-ticket-menu-target" aria-hidden />
      </Menu.Target>
      <Menu.Dropdown>
        <Menu.Item leftSection={<IconClock size={16} />} onClick={() => void remove(true)}>
          <Trans>Hide until a new season</Trans>
        </Menu.Item>
        <Menu.Item leftSection={<IconEyeOff size={16} />} onClick={() => void remove(false)}>
          <Trans>Not reading this one</Trans>
        </Menu.Item>
      </Menu.Dropdown>
    </Menu>
  )
}

/** "Season 2 ends at ch. 100". MangaBaka labels a season S2 or S3P1, and a film by its name. */
function endsAt(label: string | null, coveredTo: number): string {
  const season = label?.match(/^S(\d+)(?:P(\d+))?$/i)
  if (season?.[2]) {
    const [, number, part] = season
    return now`Season ${number} part ${part} ends at ch. ${coveredTo}`
  }
  if (season) {
    const number = season[1]
    return now`Season ${number} ends at ch. ${coveredTo}`
  }
  return label ? now`${label} ends at ch. ${coveredTo}` : now`Anime ends at ch. ${coveredTo}`
}

/**
 * "Start at ch. 101". The server names the chapter where the library lists it. With numbers that start again in
 * every volume the next one can be lower than the last, so the volume goes with it.
 */
function startsAt(label: string | null, coveredTo: number): string {
  const chapter = label === null ? Math.floor(coveredTo) + 1 : /(?:^|\s)Ch\.\s*(\S+)$/.exec(label)?.[1]
  if (chapter !== undefined && !(Number(chapter) <= coveredTo)) return now`Start at ch. ${chapter}`
  const name = serverChapterLabel(label!)
  return now`Start at ${name}`
}

// Memoized: `item` keeps its reference across renders, so unrelated Home state does not re-render the tickets.
const AnimeTicket = memo(function AnimeTicket({
  item,
  onOpen,
}: {
  item: HomeAnimeResumeItem
  onOpen: (item: RecommendationItem) => void
}) {
  const { t } = useLingui()
  const { seriesId, seriesTitle, coveredTo, catalogue, coverUrl } = item
  const resume = item.resumeChapterLabel
    ? serverChapterLabel(item.resumeChapterLabel, false)
    : chapterLabel(Math.floor(coveredTo) + 1)
  // Unknown: the bar ends in a fade and no number is claimed.
  const left = item.lastChapter === null ? null : Math.max(0, Math.floor(item.lastChapter) - Math.floor(coveredTo))
  const share = left === null ? 50 : (coveredTo / (coveredTo + left)) * 100
  const adds = seriesId == null && catalogue
  const open = adds ? () => onOpen(adds) : undefined

  const cover = <Thumb src={coverUrl} thumbHash={catalogue?.thumbHash} size="lg" width={84} />
  return (
    <div className="anime-ticket" data-reflow={`title:${item.mangaBakaId}`}>
      {/* The title is the link; the cover only repeats it. */}
      {open ? (
        <button type="button" className="anime-ticket-cover" tabIndex={-1} aria-hidden onClick={open}>
          {cover}
        </button>
      ) : (
        <Link to={`/series/${seriesId}`} className="anime-ticket-cover" tabIndex={-1} aria-hidden>
          {cover}
        </Link>
      )}
      <div className="anime-ticket-body">
        <div className="anime-ticket-head">
          {open ? (
            <button type="button" className="anime-ticket-title" title={seriesTitle} onClick={open}>
              {seriesTitle}
            </button>
          ) : (
            <Link to={`/series/${seriesId}`} className="anime-ticket-title" title={seriesTitle}>
              {seriesTitle}
            </Link>
          )}
          <AnimeResumeCardMenu item={item} />
        </div>
        <span className="anime-ticket-season" title={item.animeTitle}>
          {endsAt(item.coveredLabel, coveredTo)}
        </span>
        <span className="anime-ticket-start">{startsAt(item.resumeChapterLabel, coveredTo)}</span>
        <span className="anime-ticket-bar" data-open={left === null || undefined} aria-hidden>
          <span style={{ width: `${share}%` }} />
          <span />
        </span>
        <div className="anime-ticket-foot">
          <span className="anime-ticket-seen">
            <IconDeviceTv size={13} aria-hidden />
            <Trans>1 to {coveredTo}</Trans>
          </span>
          {!!left && <span>{plural(left, { one: '# more', other: '# more' })}</span>}
          {open ? (
            <Button
              variant="default"
              size="xs"
              leftSection={<IconPlus size={16} />}
              aria-label={t`View and add ${seriesTitle}`}
              onClick={open}
            >
              <Trans>Add</Trans>
            </Button>
          ) : item.resumeDownloaded && item.resumeChapterId !== null ? (
            <Button
              component={Link}
              to={`/read/${item.resumeChapterId}`}
              size="xs"
              leftSection={<IconBook size={16} />}
              aria-label={t`Start ${seriesTitle}, ${resume}`}
            >
              {resume}
            </Button>
          ) : (
            <Button component={Link} to={`/series/${seriesId}`} variant="default" size="xs">
              <Trans>Open series</Trans>
            </Button>
          )}
        </div>
      </div>
    </div>
  )
})
