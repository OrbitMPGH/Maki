/* oxlint-disable react/only-export-components */
import { Group, Text, type MantineSpacing } from '@mantine/core'
import { plural } from '@lingui/core/macro'
import { Plural } from '@lingui/react/macro'
import { IconEyeOff } from '../../lib/icons'
import type { ConfirmItem } from './ConfirmDialog'

/** Up to three of them, then how many more. */
function namesOf(names: string[]): string {
  const first = names.slice(0, 3).join(', ')
  const more = names.length - 3
  return more > 0 ? plural(more, { one: `${first} and # more`, other: `${first} and # more` }) : first
}

/** The line of a confirm that names the picks out of sight. Nothing when all of them can be seen. */
export function hiddenPicksItem(names: string[] | undefined): ConfirmItem[] {
  if (!names?.length) return []
  return [
    {
      effect: 'note',
      icon: IconEyeOff,
      label: <Plural value={names.length} one="# of them is hidden by the filter" other="# of them are hidden by the filter" />,
      note: namesOf(names),
    },
  ]
}

/** The same line in a window that isn't a confirm. With `names` for one that moves files. */
export function HiddenPicksLine({ count, names, mb }: { count: number; names?: string[]; mb?: MantineSpacing }) {
  if (count === 0) return null
  return (
    <Group gap={8} wrap="nowrap" align="flex-start" mb={mb}>
      <IconEyeOff size={16} style={{ flexShrink: 0, marginTop: 2 }} aria-hidden />
      <Text size="sm">
        <Plural value={count} one="# of them is hidden by the filter" other="# of them are hidden by the filter" />
        {names && names.length > 0 && (
          <Text span size="sm" c="var(--ink-3)" display="block">
            {namesOf(names)}
          </Text>
        )}
      </Text>
    </Group>
  )
}
