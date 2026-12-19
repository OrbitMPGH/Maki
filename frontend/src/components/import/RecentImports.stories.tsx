import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { getJson } from '../../../.storybook/mocks/api'
import { bodyOf, clickBtn, dialogOf, seeRole, seeText, textPlay } from '../../../.storybook/storyHelpers'
import { RecentImports, UndoBatchButton } from './RecentImports'

const meta = { component: RecentImports, tags: ['ai-generated'], args: { rootFolderId: 1, onUndone: fn() }, parameters: { layout: 'padded' } } satisfies Meta<typeof RecentImports>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: textPlay('Recent imports', /but not every file could be put back/, 'Maki is still looking for sources. Undoing stops the search.', 'The series was removed since, nothing to undo.'),
}
export const UndoOneFolder: Story = {
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Undo' }))[0])
    await clickBtn(await dialogOf('Undo the import of Starlit Ferry (2023) [Digital]?', canvasElement), userEvent, 'Undo import')
    await waitFor(() => expect(args.onUndone).toHaveBeenCalled())
    await seeText(bodyOf(canvasElement), 'Undid the import of 1 folder')
  },
}
export const UndoWholeBatch: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Undo all')
    await clickBtn(await dialogOf(undefined, canvasElement), userEvent, 'Undo import')
    await seeText(bodyOf(canvasElement), 'The series has been read since, so it cannot be undone.')
  },
}
export const NoRecentImports: Story = { parameters: { msw: [getJson('/libraryimport/batches', [])] } }
export const UndoThisImportButton: Story = {
  render: () => <UndoBatchButton batchId="batch-a" count={2} onUndone={fn()} />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Undo this import')
    await seeRole(bodyOf(canvasElement), 'dialog', 'Undo the import of 2 folders?')
  },
}
