import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { i18n } from '@lingui/core'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

vi.mock('../../lib/announce', () => ({ announce: vi.fn() }))
vi.mock('../../lib/toast', () => ({ notifications: { show: vi.fn() } }))

import { ApiError } from '../../api/client'
import { setA11yPref } from '../../lib/a11yPrefs'
import { announce } from '../../lib/announce'
import { notifications } from '../../lib/toast'
import { saveErrorReason, useInstantSave } from './useInstantSave'

let root: Root
let field: ReturnType<typeof useInstantSave<string>>

function Probe({ value, save }: { value: string; save: (next: string) => unknown }) {
  field = useInstantSave({ value, save })
  return null
}
const show = (value: string, save: (next: string) => unknown) => act(async () => root.render(<Probe value={value} save={save} />))

beforeEach(() => {
  i18n.loadAndActivate({ locale: 'en', messages: {} })
  vi.useFakeTimers()
  vi.mocked(announce).mockClear()
  vi.mocked(notifications.show).mockClear()
  root = createRoot(document.createElement('div'))
})
afterEach(async () => {
  await act(async () => root.unmount())
  setA11yPref('toastTiming', 'standard')
  vi.useRealTimers()
})

it('is heard once per save, however many changes went into it', async () => {
  const answers: (() => void)[] = []
  await show('a', () => new Promise<void>((resolve) => answers.push(resolve)))
  await act(async () => {
    field.change('b')
    field.change('c')
  })
  await act(async () => answers[0]())
  expect(announce).not.toHaveBeenCalled()
  await act(async () => answers[1]())
  expect(vi.mocked(announce).mock.calls).toEqual([['Saved']])
  expect(field.value).toBe('c')
})

it('hands the row a reason and Retry when it fails', async () => {
  await show('a', async () => {
    throw new ApiError(400, 'That name is taken.', null)
  })
  await act(async () => field.change('b'))
  expect(field.value).toBe('a')
  expect(field.cue).toMatchObject({ phase: 'failed', reason: 'That name is taken.' })
  expect(field.cue.retry).toBeTypeOf('function')
  expect(field.cue.undo).toBeUndefined()
})

it('stays longer when notifications are set to', async () => {
  setA11yPref('toastTiming', 'longer')
  await show('a', () => {})
  await act(async () => field.change('b'))
  await act(async () => vi.advanceTimersByTime(4900))
  expect(field.cue.phase).toBe('saved')
  await act(async () => vi.advanceTimersByTime(200))
  expect(field.cue.phase).toBe('idle')
})

it('still saves when the card closes first', async () => {
  const sent: string[] = []
  const answers: (() => void)[] = []
  await show('a', (next) => {
    sent.push(next)
    return new Promise<void>((resolve) => answers.push(resolve))
  })
  await act(async () => {
    field.change('b')
    field.change('c')
  })
  await act(async () => root.render(null))
  await act(async () => answers[0]())
  expect(sent).toEqual(['b', 'c'])
})

it('says in a toast that it failed when the card has closed, and only then', async () => {
  const fail: (() => void)[] = []
  const save = () => new Promise<void>((_, reject) => fail.push(() => reject(new ApiError(400, 'That name is taken.', null))))
  await show('a', save)
  await act(async () => field.change('b'))
  await act(async () => fail[0]())
  expect(notifications.show).not.toHaveBeenCalled()
  await act(async () => field.change('c'))
  await act(async () => root.render(null))
  await act(async () => fail[1]())
  expect(notifications.show).toHaveBeenCalledExactlyOnceWith(
    expect.objectContaining({ message: 'Not saved. That name is taken.' }),
  )
})

it('words an unreachable server itself and passes on what the server said', () => {
  expect(saveErrorReason(new TypeError('Failed to fetch'))).toBe('Maki did not answer.')
  expect(saveErrorReason(new ApiError(502, 'The server returned an error (502).', null))).toBe('Maki did not answer.')
  expect(saveErrorReason(new ApiError(409, 'Something else changed it.', null))).toBe('Something else changed it.')
})
