import type { Meta, StoryObj } from '@storybook/react-vite'
import { useQuery } from '@tanstack/react-query'
import { Text } from '@mantine/core'
import { expect, waitFor, within } from 'storybook/test'
import { ListState, SkeletonRows } from '../components/ui/ListState'

const meta: Meta = { title: 'Lib/Inline errors', tags: ['ai-generated'], parameters: { layout: 'padded' } }
export default meta
type Story = StoryObj

const failing = (message: string) => () => Promise.reject(new Error(message))
const toastsSaying = (text: string) => [...document.querySelectorAll('.maki-toast')].filter((t) => t.textContent?.includes(text))

function FailingList() {
  const query = useQuery({ queryKey: ['story', 'inline-list'], queryFn: failing('The rules file is locked') })
  return <ListState query={query} skeleton={<SkeletonRows />} errorTitle="Couldn't load your rules" empty={null}><Text>Rows</Text></ListState>
}

export const ListShowsItsOwnError: Story = {
  render: () => <FailingList />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('alert')).toHaveTextContent("Couldn't load your rules")
    await expect(canvas.getByText('The rules file is locked')).toBeVisible()
    await new Promise((r) => setTimeout(r, 600))
    await expect(toastsSaying('The rules file is locked')).toHaveLength(0)
  },
}

function NoInlineError() {
  const query = useQuery({ queryKey: ['story', 'no-inline'], queryFn: failing('The shelf could not be read') })
  return <Text>{query.data === undefined ? 'Nothing here says it failed' : 'Loaded'}</Text>
}

export const NothingInlineStillToasts: Story = {
  render: () => <NoInlineError />,
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(toastsSaying('The shelf could not be read')).toHaveLength(1))
    await expect(within(canvasElement).getByText('Nothing here says it failed')).toBeVisible()
  },
}
