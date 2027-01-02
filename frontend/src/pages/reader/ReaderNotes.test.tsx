import { act, useContext, useLayoutEffect, useState } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { i18n } from '@lingui/core'
import { I18nProvider } from '@lingui/react'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import type { ReaderManifest } from '../../api/reader'
import { NoteDraftContext } from '../../components/notes/noteDrafts'

vi.mock('./NotesMargin', () => ({
  default: function Margin({ chapterId, kept }: { chapterId: number; kept: boolean }) {
    const [text, setText] = useState('')
    const draft = useContext(NoteDraftContext)
    useLayoutEffect(() => {
      if (!text || !draft) return
      draft(1)
      return () => draft(-1)
    }, [text, draft])
    return <button data-chapter={chapterId} data-kept={kept} onClick={() => setText((now) => (now ? '' : 'typed'))}>{text}</button>
  },
}))

import ReaderNotes from './ReaderNotes'

const onDraft = vi.fn()
let root: Root
let host: HTMLElement
const show = (chapterId: number, { away = false, page = 3 }: { away?: boolean; page?: number | null } = {}) =>
  act(async () =>
    root.render(
      <I18nProvider i18n={i18n}>
        <ReaderNotes
          manifest={{ chapterId, seriesId: 1, pageCount: 20, label: '1' } as unknown as ReaderManifest}
          away={away} onDraft={onDraft} page={page}
          margin={{ page: page ?? 0, shownPages: [0], finished: false } as never}
          loaded={false} onLoadFailed={vi.fn()} opened={false} onClose={vi.fn()} phoneSheet={false}
          threadId={null} onGoToPage={vi.fn()} beside onBeside={vi.fn()}
        />
      </I18nProvider>,
    ),
  )
const margin = () => host.querySelector('button')
const press = () => act(async () => margin()!.click())

beforeEach(() => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host)
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
})

it('keeps a note being written through a chapter change, and lets go of it once it is done', async () => {
  await show(1)
  await press()
  expect(onDraft).toHaveBeenLastCalledWith(true)
  await show(1, { page: null })
  await show(1, { away: true })
  await show(2, { away: true })
  await show(2)
  expect(margin()!.textContent).toBe('typed')
  expect(margin()!.dataset).toMatchObject({ chapter: '1', kept: 'true' })
  await press()
  expect(onDraft).toHaveBeenLastCalledWith(false)
  expect(margin()!.dataset).toMatchObject({ chapter: '2', kept: 'false' })
})

it('follows the chapter when nothing is being written', async () => {
  await show(1)
  await show(1, { away: true })
  expect(margin()).toBeNull()
  await show(2)
  expect(margin()!.dataset).toMatchObject({ chapter: '2', kept: 'false' })
})
