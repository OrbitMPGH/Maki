import { memo, useRef, useState, type ReactNode } from 'react'
import { LazyOverlay } from '../LazyOverlay'
import { coverSrcSet, RAIL_CARD_SIZES, smallCoverUrl } from '../../lib/coverSrcSet'
import { Link } from 'react-router-dom'
import { ActionIcon, Button, Group, Menu, Modal, SimpleGrid, Text } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { IconClock, IconDeviceTv, IconDots, IconEyeOff, IconPlus } from '../../lib/icons'
import { useDismissFromAnimeRail, useHomeFromAnimeAll, type HomeAnimeResumeItem } from '../../api/animeResume'
import { errorText } from '../../api/errorText'
import { notifications, errToast } from '../../lib/toast'
import type { RecommendationItem } from '../../api/hooks'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { PosterSkeletons } from '../PosterSkeletons'
import { EmptyState } from '../ui/EmptyState'
import { ModalFooter, ModalHeading } from '../ui/ModalShell'
import { MODAL_SIZE } from '../ui/modalSizes'
import { Rail } from '../ui/Rail'
import { DensityMenu, useDensityPref } from '../ui/viewPrefs'
import { chapterLabel, serverChapterLabel } from '../../format'
import { fadeInImage } from '../../lib/useImageReveal'

export function AnimeResumeRail({ items, onOpen }:  { items: HomeAnimeResumeItem[]; onOpen: (item: RecommendationItem) => void }) {
  return (
    <Rail>
      {items.map((item) => (
        <div key={item.mangaBakaId} className="discover-rail-item reading-card"><AnimeResumeCard item={item} onOpen={onOpen} /><AnimeResumeCardMenu item={item} /></div>
      ))}
    </Rail>
  )
}

export function AnimeResumeExpandModal({ opened, onClose, onOpen }:  { opened: boolean; onClose: () => void; onOpen: (item: RecommendationItem) => void }) {
  const { t } = useLingui()
  const { data, isLoading, isError, refetch } = useHomeFromAnimeAll(opened)
  const { density, setDensity, cols } = useDensityPref('fromanime-expand')
  const items = data?.items
  const phone = useMediaQuery('(max-width: 48em)') ?? false
  return (
    <Modal
      opened={opened} onClose={onClose} size={MODAL_SIZE.xwide} fullScreen={phone}
      title={
        <span className="modal-heading-row"><IconDeviceTv size={16} className="panel-title-icon" aria-hidden /><ModalHeading title={<Trans>Continue from the anime</Trans>} /></span>
      }
    >
      {isError ? (<EmptyState title={t`Couldn't load this rail`} actionLabel={t`Retry`} onAction={() => void refetch()} />) : isLoading || !items ? (<PosterSkeletons density={density} />) : (
        <>
          <Group justify="flex-end" mb="sm"> <DensityMenu value={density} onChange={setDensity} /> </Group>
          <SimpleGrid cols={cols} spacing="md">
            {items.map((item) => (<div key={item.mangaBakaId} className="reading-card"><AnimeResumeCard item={item} onOpen={onOpen} /><AnimeResumeCardMenu item={item} /></div>))}
          </SimpleGrid>
        </>
      )}
      <ModalFooter status={!isError && !!items?.length && <Plural value={items.length} one="# title" other="# titles" />}>
        <Button variant="default" onClick={onClose}><Trans>Close</Trans></Button>
      </ModalFooter>
    </Modal>
  )
}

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
      <ActionIcon
        ref={buttonRef} className="reading-card-menu" variant="filled" radius="xl" size={28} aria-label={t`More options for ${seriesTitle}`}
        aria-haspopup="menu" aria-expanded={open} data-expanded={open || undefined} onPointerDown={() => { closedByPress.current = open }}
        onClick={() => {
          if (closedByPress.current) { closedByPress.current = false; return }
          setOpen(true)
        }}
      >
        <IconDots size={16} />
      </ActionIcon>
      <LazyOverlay open={open}>{(committed, onExited) => (<AnimeResumeCardMenuDropdown item={item} opened={committed && open} onExited={onExited} onClose={close} />)}</LazyOverlay>
    </>
  )
}

function AnimeResumeCardMenuDropdown({ item, opened, onExited, onClose }:  { item: HomeAnimeResumeItem; opened: boolean; onExited: () => void; onClose: () => void }) {
  const { t } = useLingui()
  const dismiss = useDismissFromAnimeRail()
  const { mangaBakaId, seriesTitle, coveredTo } = item
  const remove = async (untilNewSeason: boolean) => {
    try { await dismiss.mutateAsync({ mangaBakaId, coveredTo: untilNewSeason ? coveredTo : null }) } catch (error) {
      const reason = errorText(error)
      errToast(t`Could not remove ${seriesTitle}: ${reason}`)
      return
    }
    const id = notifications.show({
      autoClose: 8000,
      withAction: true,
      message: (
        <Group gap="xs" wrap="nowrap" justify="space-between">
          <Text size="sm">
            {untilNewSeason ? (<Trans>Hid {seriesTitle}. It comes back when you finish a new season.</Trans>) : (<Trans>Removed {seriesTitle}. It won't be suggested here again.</Trans>)}
          </Text>
          <Button
            size="xs" variant="subtle" style={{ flexShrink: 0 }}
            onClick={() => {
              notifications.hide(id)
              dismiss.mutateAsync({ mangaBakaId, restore: true }).catch((error: unknown) => { const reason = errorText(error); errToast(t`Could not restore ${seriesTitle}: ${reason}`) })
            }}
          >
            <Trans>Undo</Trans>
          </Button>
        </Group>
      ),
    })
  }
  return (
    <Menu opened={opened} onChange={(next) => !next && onClose()} onExitTransitionEnd={onExited} withinPortal position="bottom-end" shadow="md">
      <Menu.Target><span className="reading-card-menu" style={{ width: 28, height: 28, visibility: 'hidden', pointerEvents: 'none' }} aria-hidden /></Menu.Target>
      <Menu.Dropdown>
        <Menu.Item leftSection={<IconClock size={16} />} onClick={() => void remove(true)}><Trans>Hide until a new season</Trans></Menu.Item>
        <Menu.Item leftSection={<IconEyeOff size={16} />} onClick={() => void remove(false)}><Trans>Not reading this one</Trans></Menu.Item>
      </Menu.Dropdown>
    </Menu>
  )
}
const AnimeResumeCard = memo(function AnimeResumeCard({ item, onOpen }:  { item: HomeAnimeResumeItem; onOpen: (item: RecommendationItem) => void }) {
  const { t } = useLingui()
  const title = item.seriesTitle
  if (item.seriesId == null && item.catalogue) {
    const catalogue = item.catalogue
    return (
      <div className="cover-card discover-card">
        <button type="button" className="discover-card-action" aria-label={t`View and add ${title}`} onClick={() => onOpen(catalogue)} />
        <AnimeResumePoster item={item}><span className="discover-corner" data-add="true" data-tip={t`View and add`} aria-hidden="true"><IconPlus size={16} /></span></AnimeResumePoster>
      </div>
    )
  }
  return <Link to={`/series/${item.seriesId}`} className="cover-card"> <AnimeResumePoster item={item} /> </Link>
})

function AnimeResumePoster({ item, children }: { item: HomeAnimeResumeItem; children?: ReactNode }) {
  const next = Math.floor(item.coveredTo) + 1
  return (
    <div className="cover-poster">
      {item.coverUrl ? (<img {...fadeInImage} src={smallCoverUrl(item.coverUrl)} srcSet={coverSrcSet(item.coverUrl)} sizes={RAIL_CARD_SIZES} alt="" loading="lazy" decoding="async" />) : (<div className="cover-placeholder" aria-hidden>{item.seriesTitle}</div>)}
      <div className="cover-scrim" />
      <div className="cover-corners">
        <div className="cover-corner cover-corner-left">
          <span className="cover-chapter" data-tip={item.animeTitle}><span>{item.resumeChapterLabel ? serverChapterLabel(item.resumeChapterLabel) : chapterLabel(next)}</span></span>
        </div>
      </div>
      {children}
      <div className="cover-meta">
        <span className="cover-title" title={item.seriesTitle}> {item.seriesTitle} </span>
        <div className="cover-row"><span><Trans>Anime ends at ch. {item.coveredTo}</Trans></span></div>
      </div>
    </div>
  )
}
