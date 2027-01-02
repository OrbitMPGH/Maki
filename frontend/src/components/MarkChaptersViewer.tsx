import { useEffect, useRef, useState } from 'react'
import { Button, Select, UnstyledButton } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { marksPageUrl, marksThumbUrl, type MarkedChapterDto } from '../api/chapterMarks'
import { chapterLabel } from '../format'
import { avifSupport, avifSupportNow } from '../lib/avifSupport'
import { IconCheck, IconChevronLeft, IconChevronRight } from '../lib/icons'
import { useImageReveal } from '../lib/useImageReveal'
import { useKeptValue } from '../lib/useKeptValue'
import type { Starts } from './MarkChaptersModal'
import { Modal } from './ui/Modal'
import { ModalHeading } from './ui/ModalShell'

/**
 * One page of the file at nearly the size of the window, to leaf through when a thumbnail does not show
 * whether a chapter starts there. Marks the same starts as the grid behind it.
 */
export function MarkChaptersViewer({
  fileId,
  version,
  pageCount,
  page,
  onPage,
  onClose,
  pageName,
  chapters,
  starts,
  active,
  onActive,
  onMark,
  onClear,
}: {
  fileId: number
  version: string
  pageCount: number
  page: number | null
  onPage: (page: number) => void
  onClose: () => void
  pageName: (page: number) => string
  chapters: MarkedChapterDto[]
  starts: Starts
  active: number | null
  onActive: (chapter: number) => void
  onMark: (page: number) => void
  onClear: (chapter: number) => void
}) {
  const { t } = useLingui()
  const at = useKeptValue(page) ?? 0
  const opened = page !== null
  const stage = useRef<HTMLDivElement>(null)
  // The page's address waits for the browser's AVIF answer, which may not be in yet.
  const [ready, setReady] = useState(() => avifSupportNow() !== null)
  useEffect(() => {
    if (!ready) void avifSupport().then(() => setReady(true))
  }, [ready])

  // The button pressed goes away with what it did, and would take the keyboard's place with it.
  const mark = () => {
    onMark(at)
    stage.current?.focus()
  }

  useEffect(() => {
    if (!opened) return
    const onKey = (e: KeyboardEvent) => {
      const step = e.key === 'ArrowLeft' ? -1 : e.key === 'ArrowRight' ? 1 : 0
      const next = at + step
      if (step === 0 || next < 0 || next >= pageCount) return
      // A search opened over this window keeps its keys.
      const dialog = e.target instanceof Element ? e.target.closest('[role="dialog"]') : null
      if (dialog && !dialog.contains(stage.current)) return
      e.preventDefault()
      onPage(next)
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [opened, at, pageCount, onPage])

  // The pages either side, so leafing through does not wait for each one.
  useEffect(() => {
    if (!opened || !ready) return
    for (const near of [at + 1, at - 1, at + 2]) {
      const src = near >= 0 && near < pageCount ? marksPageUrl(fileId, near, version) : null
      if (src) new Image().src = src
    }
  }, [opened, ready, at, pageCount, fileId, version])

  const here = [...starts].find(([, start]) => start.page === at)
  const hereLabel = here && chapterLabel(here[0])
  const activeLabel = active === null ? null : chapterLabel(active)

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      dirty={false}
      phone="full"
      size="100%"
      xOffset={0}
      yOffset={0}
      radius={0}
      classNames={{ header: 'marks-view-header', title: 'marks-view-title', body: 'marks-view-body', content: 'marks-view' }}
      title={
        <div className="marks-view-bar">
          <ModalHeading title={pageName(at)} />
          <div className="marks-view-tools">
            <Select
              size="xs"
              className="marks-view-chapter"
              aria-label={t`Chapter`}
              placeholder={t`Pick a chapter`}
              data={chapters.map((c) => {
                const label = chapterLabel(c.number)
                const start = starts.get(c.number)
                const where = start && pageName(start.page)
                return { value: String(c.number), label: where ? t`${label} · ${where}` : label }
              })}
              value={active === null ? null : String(active)}
              allowDeselect={false}
              onChange={(value) => {
                if (value === null) return
                onActive(Number(value))
                const start = starts.get(Number(value))
                if (start) onPage(start.page)
              }}
            />
            {here && !here[1].unsure ? (
              <>
                <span className="marks-view-here" role="status">
                  <IconCheck size={16} aria-hidden />
                  <Trans>{hereLabel} starts here</Trans>
                </span>
                <Button
                  size="xs"
                  variant="default"
                  onClick={() => {
                    onClear(here[0])
                    stage.current?.focus()
                  }}
                >
                  <Trans>Clear</Trans>
                </Button>
              </>
            ) : here ? (
              <Button size="xs" color="var(--warn)" variant="light" onClick={mark}>
                <Trans>Confirm {hereLabel}</Trans>
              </Button>
            ) : (
              activeLabel && (
                <Button size="xs" onClick={mark}>
                  <Trans>Start {activeLabel} here</Trans>
                </Button>
              )
            )}
          </div>
        </div>
      }
    >
      <div className="marks-view-stage" ref={stage} tabIndex={-1} data-autofocus>
        <FullPage
          key={at}
          thumb={marksThumbUrl(fileId, at, version)}
          src={opened && ready ? marksPageUrl(fileId, at, version) : null}
          name={pageName(at)}
        />
        <UnstyledButton
          className="marks-view-step"
          data-side="left"
          aria-label={t`Previous page`}
          disabled={at === 0}
          onClick={() => onPage(at - 1)}
        >
          <IconChevronLeft size={28} />
        </UnstyledButton>
        <UnstyledButton
          className="marks-view-step"
          data-side="right"
          aria-label={t`Next page`}
          disabled={at === pageCount - 1}
          onClick={() => onPage(at + 1)}
        >
          <IconChevronRight size={28} />
        </UnstyledButton>
      </div>
    </Modal>
  )
}

/** The thumbnail holds the place, blurry, until the page itself is there. */
function FullPage({ thumb, src, name }: { thumb: string | null; src: string | null; name: string }) {
  const reveal = useImageReveal(src)
  return (
    <>
      {thumb && <img src={thumb} alt="" className="marks-view-page" />}
      {src && <img {...reveal} src={src} alt={name} className="marks-view-page" />}
    </>
  )
}
