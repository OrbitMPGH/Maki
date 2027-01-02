import { act, useRef, type ComponentProps } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { i18n } from '@lingui/core'
import { I18nProvider } from '@lingui/react'
import { afterEach, beforeEach, expect, it } from 'vitest'
import type { ChapterDto } from '../../api/types'
import { ChapterRangeBar } from './ChapterRangeBar'
import { rangeScale } from './chapterRange'

type BarProps = ComponentProps<typeof ChapterRangeBar>

const chaptersFrom = (first: number) =>
  Array.from({ length: 251 - first }, (_, i) => ({ id: first + i, number: first + i, hasFile: true, isOneShot: false }) as unknown as ChapterDto)

function Bar({ chapters, tbody }: { chapters: ChapterDto[]; tbody: HTMLElement }) {
  const places = useRef({ indexAt: (y: number) => Math.max(0, Math.min(chapters.length - 1, Math.floor(y / 40))) })
  return (
    <ChapterRangeBar
      scale={rangeScale(chapters)!}
      chapters={chapters}
      progress={new Map()}
      rows={chapters.toReversed().map((chapter) => ({ kind: 'chapter', chapter })) as unknown as BarProps['rows']}
      descending
      phone={false}
      places={places as unknown as BarProps['places']}
      tbody={tbody as BarProps['tbody']}
      listTop={() => 0}
      onGo={() => {}}
    />
  )
}

let root: Root
let host: HTMLElement
const errors: unknown[] = []
beforeEach(() => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  errors.length = 0
  host = document.body.appendChild(document.createElement('div'))
  root = createRoot(host, { onUncaughtError: (error) => errors.push(error) })
})
afterEach(async () => {
  await act(async () => root.unmount())
  host.remove()
})

it('stays when the list gets shorter under it', async () => {
  const tbody = document.createElement('div')
  tbody.style.height = '9000px'
  document.body.append(tbody)
  const show = (chapters: ChapterDto[]) =>
    act(async () => {
      root.render(
        <I18nProvider i18n={i18n}>
          <Bar chapters={chapters} tbody={tbody} />
        </I18nProvider>,
      )
      await new Promise((done) => setTimeout(done, 100))
    })
  const slider = () => host.querySelector('[role=slider]')
  await show(chaptersFrom(1))
  expect(slider()).not.toBeNull()
  // The newest stood last in the bar, in a part the shorter list doesn't have.
  try {
    await show(chaptersFrom(21))
  } catch (error) {
    errors.push(error)
  }
  expect(errors).toEqual([])
  expect(Number(slider()?.getAttribute('aria-valuenow'))).toBeLessThanOrEqual(Number(slider()?.getAttribute('aria-valuemax')))
  tbody.remove()
})
