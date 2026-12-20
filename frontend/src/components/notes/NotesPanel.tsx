import '../../styles/notes.css'
import { useEffect, useMemo, useRef, useState } from 'react'
import { Drawer, Group, SegmentedControl, Skeleton, Stack, Text } from '@mantine/core'
import { IconCloudOff } from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { errorText } from '../../api/errorText'
import { notePage } from '../../api/notes'
import { reduceMotion } from '../../lib/a11yPrefs'
import NoteComposer, { type ComposerValues } from './NoteComposer'
import NoteThread from './NoteThread'
import { usePhoneSheet } from './phone'
import { NoteDialogLayerContext } from './noteDialogLayer'
import { useNotesWorkspace } from './useNotesWorkspace'
import { EmptyState } from '../ui/EmptyState'
import { ListError } from '../ui/ListState'

type Scope = 'page' | 'chapter'

export default function NotesPanel({
  opened,
  onClose,
  chapterId,
  seriesId,
  chapterLabel,
  inReader = false,
  page = null,
  pinPage = null,
  pageCount,
  spoilerGuard = false,
  initialThreadId = null,
  onGoToPage,
  zIndex,
}:  {
  opened: boolean; onClose: () => void; chapterId: number; seriesId: number; chapterLabel: string; inReader?: boolean; page?: number | null;
  pinPage?: number | null; pageCount?: number; spoilerGuard?: boolean; initialThreadId?: number | null; onGoToPage?: (page: number) => void;
  zIndex?: number;
}) {
  const { t } = useLingui()
  const phone = usePhoneSheet()
  const modeless = inReader && !phone
  const layer = useMemo(() => ({ zIndex: zIndex === undefined ? undefined : zIndex + 1 }), [zIndex])
  const [readyToOpen, setReadyToOpen] = useState(() => !opened || reduceMotion())
  useEffect(() => {
    if (readyToOpen) return
    const frame = requestAnimationFrame(() => setReadyToOpen(true))
    return () => cancelAnimationFrame(frame)
  }, [readyToOpen])
  return (
    <Drawer
      opened={opened && readyToOpen} onClose={onClose} position={phone ? 'bottom' : 'right'} size={phone ? '80dvh' : 'md'} zIndex={zIndex} title={t`Notes, ${chapterLabel}`}
      withOverlay={!modeless} trapFocus={!modeless} lockScroll={!modeless} closeOnClickOutside={!modeless} closeOnEscape={!inReader} returnFocus
      classNames={{ content: 'notes-drawer notes-surface', body: 'notes-drawer-body', title: 'notes-drawer-title', close: 'notes-close' }}
    >
      <NoteDialogLayerContext.Provider value={layer}>
        <NotesPanelBody
          chapterId={chapterId} seriesId={seriesId} page={page} pinPage={pinPage} pageCount={pageCount} spoilerGuard={spoilerGuard}
          initialThreadId={initialThreadId} onGoToPage={onGoToPage} takeFocus={modeless}
        />
      </NoteDialogLayerContext.Provider>
    </Drawer>
  )
}

export function NotesPanelBody({
  chapterId,
  seriesId,
  page = null,
  pinPage = null,
  pageCount,
  spoilerGuard = false,
  initialThreadId = null,
  onGoToPage,
  takeFocus = false,
  lockPage = false,
}:  {
  chapterId: number; seriesId: number; page?: number | null; pinPage?: number | null; pageCount?: number; spoilerGuard?: boolean;
  initialThreadId?: number | null; onGoToPage?: (page: number) => void; takeFocus?: boolean; lockPage?: boolean;
}) {
  const { t } = useLingui()
  const workspace = useNotesWorkspace(chapterId, seriesId)
  const { notes, mutations, threadActions, unavailable, readOnly } = workspace
  const { singleUser, incognito, hasDisplayName, loginName } = workspace.who
  const [picked, setPicked] = useState<Scope | null>(initialThreadId === null ? null : 'chapter')
  const [createError, setCreateError] = useState<string | null>(null)
  const [focusId] = useState(initialThreadId)
  const panel = useRef<HTMLDivElement>(null)
  useEffect(() => { if (takeFocus) panel.current?.focus() }, [takeFocus])
  const roots = useMemo(() => notes.data ?? [], [notes.data])
  const onPage = page !== null && roots.some((n) => notePage(n, pageCount) === page)
  const scope: Scope = page === null ? 'chapter' : lockPage ? 'page' : (picked ?? (onPage ? 'page' : 'chapter'))
  const shown = scope === 'page' ? roots.filter((n) => notePage(n, pageCount) === page) : roots
  const scrolledTo = useRef<number | null>(null)
  useEffect(() => {
    if (focusId === null || scrolledTo.current === focusId) return
    const thread = panel.current?.querySelector<HTMLElement>(`#note-thread-${focusId}`)
    if (!thread) return
    scrolledTo.current = focusId
    thread.scrollIntoView({ block: 'center' })
  }, [focusId, roots, scope])
  const create = async (values: ComposerValues) => {
    setCreateError(null)
    try { await mutations.create.mutateAsync(values) } catch (e) { setCreateError(errorText(e)); throw e }
    if (page !== null) setPicked(values.pageIndex === page ? 'page' : 'chapter')
  }
  return (
    <div className="notes-panel" ref={panel} tabIndex={-1}>
      {page !== null && !lockPage && (
        <SegmentedControl
          size="xs" fullWidth aria-label={t`Which notes to show`} value={scope} onChange={(value) => setPicked(value as Scope)}
          data={[{ label: t`This page`, value: 'page' }, { label: t`Whole chapter`, value: 'chapter' },]}
        />
      )}
      <div className="notes-list">
        {unavailable && notes.data === undefined ? (
          <Group gap={8} wrap="nowrap" className="notes-empty">
            <IconCloudOff size={18} color="var(--warn)" aria-hidden />
            <Text c="var(--ink-2)" fw={600}><Trans>Notes need a connection</Trans></Text>
          </Group>
        ) : notes.isLoading ? (<Stack gap="sm"> <Skeleton height={56} /> <Skeleton height={56} /> </Stack>) : notes.isError && notes.data === undefined ? (
          <ListError title={t`Couldn't load the notes`} error={notes.error} onRetry={notes.refetch} />
        ) : shown.length === 0 ? (
          scope === 'page' && !lockPage && roots.length > 0 ? (
            <EmptyState compact mood="asking" title={t`No notes on this page.`} actionLabel={t`Show the whole chapter`} onAction={() => setPicked('chapter')} />
          ) : (<EmptyState compact mood="asleep" title={scope === 'page' ? t`No notes on this page.` : t`No notes on this chapter yet.`} />)
        ) : (
          <Stack gap="sm">
            {shown.map((note) => (
              <NoteThread
                key={note.id} note={note} actions={threadActions} fold={spoilerGuard} readOnly={readOnly} pageCount={pageCount} onGoToPage={onGoToPage}
                singleUser={singleUser} incognito={incognito} hasDisplayName={hasDisplayName} loginName={loginName} highlighted={note.id === focusId}
              />
            ))}
          </Stack>
        )}
      </div>
      <div className="notes-compose">
        {readOnly && !(unavailable && notes.data === undefined) && (<Text size="xs" c="var(--ink-3)" mb={6}><Trans>Notes need a connection</Trans></Text>)}
        <NoteComposer
          pinPage={pinPage} singleUser={singleUser} incognito={incognito} hasDisplayName={hasDisplayName} loginName={loginName}
          pending={mutations.create.isPending} disabled={readOnly} error={createError} onSubmit={create}
        />
      </div>
    </div>
  )
}
