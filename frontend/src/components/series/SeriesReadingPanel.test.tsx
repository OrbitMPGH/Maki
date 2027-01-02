import { act } from 'react'
import { createRoot } from 'react-dom/client'
import { I18nProvider } from '@lingui/react'
import { MantineProvider } from '@mantine/core'
import { expect, it } from 'vitest'
import { seriesReadingStats } from '../../../.storybook/mocks/series'
import { i18n } from '../../i18n'
import { ReadingFootLine, SeriesReadingPanel, type ReadTimeEstimate } from './SeriesReadingPanel'

it('shows texts that arrive after it, though its data stays the same', async () => {
  const asked = new Set<string>()
  const stop = i18n.on('missing', ({ id }) => asked.add(id))
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  const host = document.createElement('div')
  const root = createRoot(host)
  const panel = <SeriesReadingPanel stats={seriesReadingStats} estimate={null} />
  await act(async () => {
    root.render(<MantineProvider><I18nProvider i18n={i18n}>{panel}</I18nProvider></MantineProvider>)
  })
  stop()
  expect(host.querySelector('h2')?.textContent).not.toMatch(/^loaded/)

  await act(async () => {
    i18n.load('en', Object.fromEntries([...asked].map((id) => [id, `loaded ${id}`])))
  })
  expect(host.querySelector('h2')?.textContent).toMatch(/^loaded/)
  act(() => root.unmount())
})

it('closes the foot line with a finish date instead of the time left once caught up', async () => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  const host = document.createElement('div')
  const root = createRoot(host)
  const estimate = { seconds: 600 } as ReadTimeEstimate
  const line = (finishedAt: string | null) =>
    act(async () => root.render(<ReadingFootLine firstReadAt="2026-10-17T10:00:00Z" finishedAt={finishedAt} estimate={estimate} />))
  await line('2026-11-06T10:00:00Z')
  expect(host.textContent).toMatch(/^Started .*Finished /)
  await line(null)
  expect(host.textContent).toMatch(/^Reading since .*to finish$/)
  act(() => root.unmount())
})
