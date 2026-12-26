import { memo, useRef, useState, type ReactNode } from 'react'
import { LazyOverlay } from '../LazyOverlay'
import { coverSrcSet, RAIL_CARD_SIZES, smallCoverUrl } from '../../lib/coverSrcSet'
import { Link } from 'react-router-dom'
import { Button, Group, Menu, Modal, SimpleGrid } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { IconClock, IconDeviceTv, IconEyeOff, IconPlus } from '../../lib/icons'
import { useDismissFromAnimeRail, useHomeFromAnimeAll, type HomeAnimeResumeItem } from '../../api/animeResume'
import { errorText } from '../../api/errorText'
import { notifications } from '../../lib/toast'
import type { RecommendationItem } from '../../api/hooks'
import { plural } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { PosterSkeletons } from '../PosterSkeletons'
import { EmptyState } from '../ui/EmptyState'
import { ModalFooter, ModalHeading } from '../ui/ModalShell'
import { MODAL_SIZE } from '../ui/modalSizes'
import { OverflowButton } from '../ui/OverflowButton'
import { Rail } from '../ui/Rail'
import { Reflow } from '../ui/Reflow'
import { DensityMenu, useDensityPref } from '../ui/viewPrefs'
import { chapterLabel, serverChapterLabel } from '../../format'
import { fadeInImage } from '../../lib/useImageReveal'
import { forget, willLeave, willReturn } from '../../lib/reflow'

/**
 * Horizontal rail of series whose anime the reader finished but the manga hasn't caught up to.
 * Same card markup as {@link RecentlyAddedRail}, but the chapter chip names the resume chapter
 * instead of the newest one, and there is no Read button: the resume chapter may not even be
 * downloaded yet, so a library card only ever opens the series page.
 *
 * A card with no library copy opens the Discover modal instead, whose Add can tick the anime's
 * chapters off in the same step.
 */
export function AnimeResumeRail({
  items,
  onOpen,
}: {
  items: HomeAnimeResumeItem[]
  onOpen: (item: RecommendationItem) => void
}) {
  return (
    <Rail>
      {items.map((item) => (
        <div key={item.mangaBakaId} className="discover-rail-item reading-card" data-reflow={`title:${item.mangaBakaId}`}>
          <AnimeResumeCard item={item} onOpen={onOpen} />
          <AnimeResumeCardMenu item={item} />
        </div>
      ))}
    </Rail>
  )
}

/** The rail's "Show all": every series it matches, as a grid, with the rail's own cards. */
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
  const { density, setDensity, cols } = useDensityPref('fromanime-expand')
  const items = data?.items
  const phone = useMediaQuery('(max-width: 48em)') ?? false
  const gridRef = useRef<HTMLDivElement>(null)

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      size={MODAL_SIZE.xwide}
      fullScreen={phone}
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
        <PosterSkeletons density={density} />
      ) : (
        <>
          <Group justify="flex-end" mb="sm">
            <DensityMenu value={density} onChange={setDensity} />
          </Group>
          <div ref={gridRef}>
            <SimpleGrid cols={cols} spacing="md">
              <Reflow within={gridRef} kind="card">
                {items.map((item) => (
                  <div key={item.mangaBakaId} className="reading-card" data-reflow={`title:${item.mangaBakaId}`}>
                    <AnimeResumeCard item={item} onOpen={onOpen} />
                    <AnimeResumeCardMenu item={item} />
                  </div>
                ))}
              </Reflow>
            </SimpleGrid>
          </div>
        </>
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
 * no interest in the manga). A sibling of the card's link, like `ReadingCardMenu`, so a click in
 * the portalled dropdown never bubbles into the link.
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
    <>
      <OverflowButton
        ref={buttonRef}
        className="reading-card-menu"
        variant="filled"
        radius="xl"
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
    </>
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
      opened={opened}
      onChange={(next) => !next && onClose()}
      onExitTransitionEnd={onExited}
      withinPortal
      position="bottom-end"
      shadow="md"
    >
      <Menu.Target>
        <span
          className="reading-card-menu"
          style={{ width: 28, height: 28, visibility: 'hidden', pointerEvents: 'none' }}
          aria-hidden
        />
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

// Memoized: `item` keeps its reference across renders, so unrelated Home state does not re-render the cards.
const AnimeResumeCard = memo(function AnimeResumeCard({
  item,
  onOpen,
}: {
  item: HomeAnimeResumeItem
  onOpen: (item: RecommendationItem) => void
}) {
  const { t } = useLingui()
  const title = item.seriesTitle

  if (item.seriesId == null && item.catalogue) {
    const catalogue = item.catalogue
    return (
      <div className="cover-card discover-card">
        <button
          type="button"
          className="discover-card-action"
          aria-label={t`View and add ${title}`}
          onClick={() => onOpen(catalogue)}
        />
        <AnimeResumePoster item={item}>
          <span className="discover-corner" data-add="true" data-tip={t`View and add`} aria-hidden="true">
            <IconPlus size={16} />
          </span>
        </AnimeResumePoster>
      </div>
    )
  }

  return (
    <Link to={`/series/${item.seriesId}`} className="cover-card">
      <AnimeResumePoster item={item} />
    </Link>
  )
})

function AnimeResumePoster({ item, children }: { item: HomeAnimeResumeItem; children?: ReactNode }) {
  const next = Math.floor(item.coveredTo) + 1

  return (
    <div className="cover-poster">
      {item.coverUrl ? (
        <img
          {...fadeInImage}
          src={smallCoverUrl(item.coverUrl)}
          srcSet={coverSrcSet(item.coverUrl)}
          sizes={RAIL_CARD_SIZES}
          alt=""
          loading="lazy"
          decoding="async"
        />
      ) : (
        <div className="cover-placeholder" aria-hidden>{item.seriesTitle}</div>
      )}
      <div className="cover-scrim" />

      <div className="cover-corners">
        <div className="cover-corner cover-corner-left">
          <span className="cover-chapter" data-tip={item.animeTitle}>
            <span>{item.resumeChapterLabel ? serverChapterLabel(item.resumeChapterLabel) : chapterLabel(next)}</span>
          </span>
        </div>
      </div>
      {children}

      <div className="cover-meta">
        <span className="cover-title" title={item.seriesTitle}>
          {item.seriesTitle}
        </span>
        <div className="cover-row">
          <span>
            <Trans>Anime ends at ch. {item.coveredTo}</Trans>
          </span>
        </div>
      </div>
    </div>
  )
}
