import type { Meta, StoryObj } from '@storybook/react-vite'
import { http, HttpResponse } from 'msw'
import { expect, waitFor } from 'storybook/test'
import { api } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { storedRecord } from '../../../.storybook/mocks/settings/record'
import type { DropFolderSettings, DropFolderStatus } from '../../api/dropFolder'
import { DropFolderSection } from './DropFolderSection'

const folder = storedRecord('/dropfolder/settings', {
  enabled: true,
  path: '/data/drop',
  intervalMinutes: 15,
  placement: 'move',
} satisfies DropFolderSettings)
const status = {
  enabled: true,
  path: '/data/drop',
  lastRunAt: '2026-11-30T09:12:00Z',
  lastError: null,
  pending: [],
} satisfies DropFolderStatus

const meta = {
  component: DropFolderSection,
  tags: ['ai-generated'],
  parameters: {
    layout: 'padded',
    msw: settingsMsw(...folder.handlers, http.get(api('/dropfolder'), () => HttpResponse.json(status))),
  },
  beforeEach: folder.reset,
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 860 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof DropFolderSection>

export default meta
type Story = StoryObj<typeof meta>

export const Rows: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Folder /data/drop' })).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Check every 15 minutes' })).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Files Move' })).toBeVisible()
    await expect(await canvas.findByText(/^Last checked/)).toBeVisible()
  },
}

/** It moves files, so even its switch waits, and Save sends the change with the rest. */
export const EverythingWaitsForSave: Story = {
  play: async ({ canvas, userEvent }) => {
    const toggle = await canvas.findByRole('switch', { name: 'Import from a drop folder' })
    await waitFor(() => expect(toggle).toBeChecked())
    await userEvent.click(toggle)
    await expect(await canvas.findByText('Import from a drop folder is not saved')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: /^Files/ }))
    await userEvent.click(await canvas.findByRole('radio', { name: /^Copy/ }))
    await expect(await canvas.findByText('2 changes are not saved')).toBeVisible()
    await expect(folder.sent).toHaveLength(0)
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(folder.sent).toEqual([{ ...folder.seed, enabled: false, placement: 'copy' }]))
    await waitFor(() => expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull())
  },
}
