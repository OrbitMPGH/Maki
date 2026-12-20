import type { ReactNode } from 'react'
import { Group } from '@mantine/core'
import type { Icon } from '../../lib/icons'
import { Note } from '../ui/Note'

export function SeriesHint({ icon, actions, dismissLabel, onDismiss, below, children }:  { icon: Icon; actions?: ReactNode; dismissLabel: string; onDismiss: () => void; below?: ReactNode; children: ReactNode }) {
  return (
    <div className="series-hint">
      <Note tone="neutral" icon={icon} action={actions && <Group gap="xs" wrap="wrap">{actions}</Group>} closeLabel={dismissLabel} onClose={onDismiss}>{children}</Note>
      {below}
    </div>
  )
}
