import '../styles/mark-chapters.css'
import { useCallback, useRef, useState } from 'react'
import { ActionIcon, Badge, Button, Skeleton, Text, UnstyledButton } from '@mantine/core'
import { plural } from '@lingui/core/macro'
import { Trans, useLingui } from '@lingui/react/macro'
import {
  marksThumbUrl,
  useChapterMarks,
  useSaveChapterMarks,
  useSuggestChapterStarts,
  type ChapterMarksDto,
  type ChapterStartsSuggestion,
} from '../api/chapterMarks'
import { chapterLabel } from '../format'
import { displayChapterTitle } from '../lib/chapterTitle'
import { IconArrowsMaximize, IconWand, IconX } from '../lib/icons'
import { reduceMotion } from '../lib/a11yPrefs'
import { notifications } from '../lib/toast'
import { useImageReveal } from '../lib/useImageReveal'
import { useKeptValue } from '../lib/useKeptValue'
import { MarkChaptersViewer } from './MarkChaptersViewer'
import { EmptyState } from './ui/EmptyState'
import { ListError, listState } from './ui/ListState'
import { Modal } from './ui/Modal'
import { ModalFooter, ModalHeading } from './ui/ModalShell'
import { MODAL_SIZE } from './ui/modalSizes'
import { Note } from './ui/Note'
import { Tooltip } from './ui/Tooltip'

export interface MarkedFile {
  fileId: number
  fileName: string
}

export interface Start {
  page: number
  /** Suggested without the page itself naming the chapter. */
  unsure?: boolean
}

/** Chapter number to where it starts. */
export type Starts = ReadonlyMap<number, Start>

/** Picks where each chapter of a volume file starts, for a file whose page names do not say. */
export function MarkChaptersModal({ file, onClose }: { file: MarkedFile | null; onClose: () => void }) {
  const { t } = useLingui()
  const [dirty, setDirty] = useState(false)
  const query = useChapterMarks(file?.fileId ?? null)
  const shownFile = useKeptValue(file)
  const answer = file ? (query.data ?? null) : null
  const lastAnswer = useKeptValue(answer)
  // The kept one is for the closing window alone. Opened with it, the window would show the marks from before
  // the last save, and Save would put those back.
  const data = file ? answer : lastAnswer
  const phase = data && shownFile ? 'ready' : listState(query)
  const close = () => {
    setDirty(false)
    onClose()
  }

  return (
    <Modal
      opened={file !== null}
      onClose={close}
      dirty={dirty || undefined}
      phone="full"
      size={MODAL_SIZE.xwide}
      title={
        <ModalHeading
          title={t`Mark chapters`}
          description={t`Each chapter then opens on its own pages, for every reader.`}
        />
      }
    >
      {phase === 'ready' && data && shownFile ? (
        <Marker key={shownFile.fileId} file={shownFile} data={data} onDirty={setDirty} onClose={close} />
      ) : phase === 'offline' ? (
        <EmptyState compact title={t`Not available offline`} />
      ) : phase === 'error' ? (
        <ListError
          title={t`Couldn't open this file`}
          error={query.error}
          onRetry={query.refetch}
          retrying={query.isFetching}
        />
      ) : (
        <div className="marks" aria-busy="true" aria-label={t`Loading pages…`}>
          <div className="marks-side">
            {[70, 82, 64, 76].map((w) => (
              <Skeleton key={w} h={14} w={`${w}%`} my={13} />
            ))}
          </div>
          <div className="marks-scroll">
            <div className="marks-pages">
              {Array.from({ length: 12 }, (_, i) => (
                <Skeleton key={i} className="marks-page" />
              ))}
            </div>
          </div>
        </div>
      )}
    </Modal>
  )
}

function Marker({
  file,
  data: latestData,
  onDirty,
  onClose,
}: {
  file: MarkedFile
  data: ChapterMarksDto
  onDirty: (dirty: boolean) => void
  onClose: () => void
}) {
  const { t } = useLingui()
  // What was open is what gets changed: a refetch meanwhile would pair this draft with marks somebody else saved.
  const [data] = useState(latestData)
  const { chapters, pageCount } = data
  const suggest = useSuggestChapterStarts()
  const save = useSaveChapterMarks()
  const [starts, setStarts] = useState<Starts>(
    () => new Map(chapters.filter((c) => c.page !== null).map((c) => [c.number, { page: c.page! }])),
  )
  const [active, setActive] = useState<number | null>(() => chapters.find((c) => c.page === null)?.number ?? null)
  const [found, setFound] = useState<ChapterStartsSuggestion | null>(null)
  const [viewing, setViewing] = useState<number | null>(null)
  const grid = useRef<HTMLDivElement>(null)
  // A suggestion can take a while, and what is marked by hand meanwhile stays.
  const latest = useRef({ starts, active })
  latest.current = { starts, active }

  const change = (next: Starts, nowActive: number | null) => {
    setStarts(next)
    setActive(nowActive)
    onDirty(!sameAs(next, data))
  }

  const nextWithout = (from: Starts, after: number | null) =>
    (chapters.find((c) => !from.has(c.number) && (after === null || c.number > after)) ??
      chapters.find((c) => !from.has(c.number)))?.number ?? null

  const byPage = new Map([...starts].map(([number, start]) => [start.page, { number, unsure: start.unsure }]))

  const show = (page: number) =>
    grid.current?.children[page]?.scrollIntoView({ block: 'center', behavior: reduceMotion() ? 'auto' : 'smooth' })

  /** The first page in sight, so Enlarge carries on from where the grid is scrolled to. */
  const firstInSight = () => {
    const pages = [...(grid.current?.children ?? [])]
    const top = grid.current?.parentElement?.getBoundingClientRect().top ?? 0
    return Math.max(0, pages.findIndex((el) => el.getBoundingClientRect().bottom > top + 40))
  }

  const closeViewer = () => {
    const page = viewing
    setViewing(null)
    if (page !== null) grid.current?.children[page]?.scrollIntoView({ block: 'nearest' })
  }

  const pickPage = (page: number) => {
    const here = byPage.get(page)
    // A page that already opens a chapter answers for that one: confirm it, or pick it to move it.
    if (here && here.number !== active) {
      if (here.unsure) change(new Map(starts).set(here.number, { page }), active)
      else setActive(here.number)
      return
    }
    if (active === null) return
    const next = new Map(starts).set(active, { page })
    change(next, nextWithout(next, active))
  }

  const clear = (number: number) => {
    const next = new Map(starts)
    next.delete(number)
    change(next, number)
  }

  const runSuggest = () =>
    suggest.mutate(file.fileId, {
      onSuccess: (answer) => {
        const { starts: now, active: picked } = latest.current
        const next = new Map(now)
        const used = new Set([...now.values()].map((s) => s.page))
        for (const s of answer.starts) {
          if (next.has(s.chapter) || used.has(s.page)) continue
          next.set(s.chapter, { page: s.page, unsure: !s.confirmed })
          used.add(s.page)
        }
        const touched = now !== starts
        change(next, touched && picked !== null && !next.has(picked) ? picked : nextWithout(next, null))
        setFound(answer)
        const first = answer.starts.length > 0 ? (answer.contentsPage ?? answer.starts[0].page) : null
        if (first !== null && !touched) show(first)
      },
    })

  const confirm = () => {
    const { fileName } = file
    save.mutate(
      { fileId: file.fileId, pageCount, starts: [...starts].map(([chapter, { page }]) => ({ chapter, page })), marks: data.marks },
      {
        onSuccess: () => {
          notifications.show({
            color: 'var(--ok)',
            message: starts.size === 0 ? t`Cleared the chapters of ${fileName}` : t`Marked the chapters of ${fileName}`,
          })
          onClose()
        },
      },
    )
  }

  const pageName = useCallback(
    (page: number) => {
      const number = data.pages?.[page] ?? page + 1
      return t`p. ${number}`
    },
    [data.pages, t],
  )
  const marked = starts.size
  const total = chapters.length
  const unsure = [...starts.values()].filter((s) => s.unsure).length
  const activeChapter = chapters.find((c) => c.number === active)
  const activeLabel = activeChapter && chapterLabel(activeChapter.number)

  return (
    <>
      <div className="marks">
        <div className="marks-side">
          <div className="marks-tools">
            <Button
              size="xs"
              variant="light"
              leftSection={<IconWand size={16} />}
              loading={suggest.isPending}
              disabled={marked === total}
              onClick={runSuggest}
            >
              <Trans>Suggest</Trans>
            </Button>
            <Button
              size="xs"
              variant="subtle"
              color="var(--neutral)"
              disabled={marked === 0}
              onClick={() => {
                change(new Map(), chapters[0]?.number ?? null)
                setFound(null)
              }}
            >
              <Trans>Clear all</Trans>
            </Button>
          </div>
          {suggest.isPending ? (
            <Note tone="info" role="status">
              <Trans>Reading the first pages for a list of chapters…</Trans>
            </Note>
          ) : (
            found && (
              <Note tone={found.starts.length === 0 || unsure > 0 ? 'warn' : 'ok'} role="status">
                {found.starts.length === 0 ? (
                  <Trans>No list of chapters found. Click the first page of each chapter instead.</Trans>
                ) : unsure > 0 ? (
                  plural(unsure, {
                    one: 'Check # chapter: its first page does not name it. Click the page to confirm.',
                    other: 'Check # chapters: their first pages do not name them. Click each page to confirm.',
                  })
                ) : found.from === 'folders' ? (
                  <Trans>Read from the folders in the file.</Trans>
                ) : (
                  <Trans>Read from the contents page.</Trans>
                )}
              </Note>
            )
          )}
          <div className="modal-list marks-list">
            {chapters.map((c) => {
              const start = starts.get(c.number)
              const label = chapterLabel(c.number)
              const title = displayChapterTitle({ ...c, fileReleaseName: null, filePath: null })
              return (
                <div key={c.id} className="modal-list-row" data-active={c.number === active || undefined}>
                  <UnstyledButton
                    className="marks-chapter"
                    aria-pressed={c.number === active}
                    onClick={() => {
                      setActive(c.number)
                      if (start) show(start.page)
                    }}
                  >
                    <Text size="sm" fw={600} c="var(--ink-hi)" className="marks-number">
                      {label}
                    </Text>
                    <Text size="sm" c="var(--ink-3)" truncate>
                      {title}
                    </Text>
                  </UnstyledButton>
                  {start?.unsure && (
                    <Badge size="sm" variant="light" color="var(--warn)">
                      <Trans>Check</Trans>
                    </Badge>
                  )}
                  {start ? (
                    <>
                      <Text size="sm" className="marks-start">
                        {pageName(start.page)}
                      </Text>
                      <Tooltip label={t`Clear`}>
                        <ActionIcon
                          size="sm"
                          variant="subtle"
                          color="var(--neutral)"
                          aria-label={t`Clear the start of ${label}`}
                          onClick={() => clear(c.number)}
                        >
                          <IconX size={16} />
                        </ActionIcon>
                      </Tooltip>
                    </>
                  ) : (
                    <Text size="sm" c="var(--ink-3)" className="marks-start">
                      <Trans>No start</Trans>
                    </Text>
                  )}
                </div>
              )
            })}
          </div>
        </div>
        <div className="marks-main">
          <div className="marks-head">
            <Text size="sm" c="var(--ink-2)" className="marks-prompt" aria-live="polite">
              {activeLabel ? (
                <Trans>
                  Click the first page of <b>{activeLabel}</b>.
                </Trans>
              ) : (
                <Trans>Pick a chapter to move its start.</Trans>
              )}
            </Text>
            <Button
              size="xs"
              variant="default"
              leftSection={<IconArrowsMaximize size={16} />}
              onClick={() => setViewing(firstInSight())}
            >
              <Trans>Enlarge</Trans>
            </Button>
          </div>
          <div className="marks-scroll">
            <div className="marks-pages" ref={grid}>
              {Array.from({ length: pageCount }, (_, page) => {
                const here = byPage.get(page)
                return (
                  <Page
                    key={page}
                    src={marksThumbUrl(file.fileId, page, data.version)}
                    name={pageName(page)}
                    chapter={here ? chapterLabel(here.number) : null}
                    unsure={here?.unsure}
                    active={here !== undefined && here.number === active}
                    onClick={() => pickPage(page)}
                    onEnlarge={() => setViewing(page)}
                  />
                )
              })}
            </div>
          </div>
        </div>
      </div>
      <MarkChaptersViewer
        fileId={file.fileId}
        version={data.version}
        pageCount={pageCount}
        page={viewing}
        onPage={setViewing}
        onClose={closeViewer}
        pageName={pageName}
        chapters={chapters}
        starts={starts}
        active={active}
        onActive={setActive}
        onMark={pickPage}
        onClear={clear}
      />
      <ModalFooter
        status={
          marked > 0 && marked < total ? (
            <Trans>
              {marked} of {total} marked. The others open the whole file.
            </Trans>
          ) : (
            <Trans>
              {marked} of {total} marked
            </Trans>
          )
        }
      >
        <Button variant="default" onClick={onClose} disabled={save.isPending}>
          <Trans>Cancel</Trans>
        </Button>
        <Button disabled={sameAs(starts, data)} loading={save.isPending} onClick={confirm}>
          <Trans>Save</Trans>
        </Button>
      </ModalFooter>
    </>
  )
}

function sameAs(starts: Starts, data: ChapterMarksDto): boolean {
  return data.chapters.every((c) => (starts.get(c.number)?.page ?? null) === c.page)
}

function Page({
  src,
  name,
  chapter,
  unsure,
  active,
  onClick,
  onEnlarge,
}: {
  src: string | null
  name: string
  chapter: string | null
  unsure?: boolean
  active: boolean
  onClick: () => void
  onEnlarge: () => void
}) {
  const { t } = useLingui()
  const reveal = useImageReveal(src)
  return (
    <div
      className="marks-page"
      data-start={chapter !== null || undefined}
      data-unsure={unsure || undefined}
      data-active={active || undefined}
    >
      <UnstyledButton
        className="marks-page-pick"
        aria-label={chapter ? t`${name}, first page of ${chapter}` : name}
        onClick={onClick}
      >
        {src && <img {...reveal} src={src} alt="" loading="lazy" decoding="async" />}
        {chapter && <span className="marks-page-chapter">{chapter}</span>}
        <span className="marks-page-n">{name}</span>
      </UnstyledButton>
      <UnstyledButton className="marks-page-enlarge" aria-label={t`Enlarge ${name}`} onClick={onEnlarge}>
        <IconArrowsMaximize size={16} />
      </UnstyledButton>
    </div>
  )
}
