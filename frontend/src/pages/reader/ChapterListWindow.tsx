import '../../styles/reader'
import { Suspense, useEffect, useId, useState, type ReactNode } from 'react'
import { Popover, UnstyledButton, VisuallyHidden } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { useChapters } from '../../api/hooks'
import { useSeriesReadProgress } from '../../api/reader'
import { LazyBoundary } from '../../components/LazyOverlay'
import { SkeletonRows } from '../../components/ui/ListState'
import { Modal } from '../../components/ui/Modal'
import { retryableLazy, useLoaded } from '../../lib/retryableLazy'
import { notifications } from '../../lib/toast'
import type { ChapterListProps } from './ChapterList'
import { OVERLAY_Z } from './overlayZ'

const LazyChapterList = retryableLazy(() => import('./ChapterList'))

/** Starts on the list's code before it is asked for. */
export const loadChapterList = () => LazyChapterList.preload()

export interface ChapterListWindowProps extends ChapterListProps {
  opened: boolean
  onOpen: () => void
  /** How much of the series is read, beside the window's name. */
  count: ReactNode
  /** What the button shows: the series and its chapter. */
  children: ReactNode
}

/**
 * The title in the top bar, which opens the chapter list under itself, or as a sheet on a phone. The
 * list's code and data load as it opens, or as soon as the pointer is on its way to it.
 */
export default function ChapterListWindow({ opened, onOpen, count, children, ...list }: ChapterListWindowProps) {
  const { t } = useLingui()
  const { seriesId, phone, onClose } = list
  const headId = useId()
  const [near, setNear] = useState(false)
  useChapters(seriesId, near && !opened)
  useSeriesReadProgress(seriesId, near && !opened)
  const approach = () => {
    loadChapterList()
    setNear(true)
  }

  const [loaded, failed] = useLoaded(LazyChapterList, opened)

  // Back to where the keyboard was. After a press with the mouse nothing keeps the focus, or it would hold the bars up.
  const [opener, setOpener] = useState<Element | null>(null)
  const [wasOpened, setWasOpened] = useState(opened)
  if (opened !== wasOpened) {
    setWasOpened(opened)
    if (opened) setOpener(document.activeElement?.matches(':focus-visible') ? document.activeElement : null)
  }
  useEffect(() => {
    if (!opened || phone) return
    return () => {
      const active = document.activeElement
      if (!(active instanceof HTMLElement) || !(active.closest('.reader-chapters') || active === document.body)) return
      if (opener instanceof HTMLElement && opener.isConnected) opener.focus({ preventScroll: true })
      else active.blur()
    }
  }, [opened, phone, opener])

  const button = (
    <UnstyledButton
      className="reader-title"
      data-opened={opened || undefined}
      aria-haspopup="dialog"
      aria-expanded={opened}
      onClick={opened ? onClose : onOpen}
      onPointerEnter={(event) => event.pointerType !== 'touch' && approach()}
      onPointerDown={approach}
      onPointerLeave={() => setNear(false)}
      onPointerCancel={() => setNear(false)}
    >
      <VisuallyHidden>{t`Chapter list`}</VisuallyHidden>
      {children}
    </UnstyledButton>
  )
  const waiting = (
    <div className="reader-chapters-body">
      <div className="reader-chapters-waiting delayed-fallback" aria-busy>
        <SkeletonRows rows={12} height={32} gap={8} />
      </div>
    </div>
  )
  const body = loaded ? (
    <LazyBoundary
      onError={() => {
        failed()
        onClose()
        notifications.show({
          color: 'var(--danger)',
          message: t`This part of Maki didn't load. Check the connection and open it again.`,
        })
      }}
    >
      <Suspense fallback={waiting}>
        <LazyChapterList {...list} />
      </Suspense>
    </LazyBoundary>
  ) : (
    waiting
  )
  const name = (
    <>
      <Trans>Chapters</Trans>
      <span className="reader-chapters-count tnum">{count}</span>
    </>
  )

  // The reader's own Escape closes both, in its place among the other layers (overlayKeys.ts).
  if (phone)
    return (
      <>
        {button}
        <Modal
          opened={opened}
          onClose={onClose}
          zIndex={OVERLAY_Z}
          title={name}
          closeOnEscape={false}
          className="reader-chapters-sheet reader-dark"
          data-mantine-color-scheme="dark"
        >
          {body}
        </Modal>
      </>
    )
  return (
    <Popover
      width={400}
      position="bottom-start"
      shadow="md"
      zIndex={OVERLAY_Z}
      opened={opened}
      onChange={(open) => !open && onClose()}
      closeOnEscape={false}
      trapFocus
      withOverlay
      overlayProps={{ backgroundOpacity: 0, zIndex: OVERLAY_Z - 1 }}
    >
      <Popover.Target>{button}</Popover.Target>
      <Popover.Dropdown
        className="reader-chapters reader-dark"
        data-mantine-color-scheme="dark"
        aria-labelledby={headId}
        p={0}
      >
        <div className="reader-chapters-head" id={headId}>{name}</div>
        {body}
      </Popover.Dropdown>
    </Popover>
  )
}
