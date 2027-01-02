import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import {
  IconAlertOctagon,
  IconAlertTriangle,
  IconBooks,
  IconCircleCheck,
  IconClock,
  IconClockPlay,
  IconDatabase,
  IconDownload,
  IconFileZip,
  IconPlayerPause,
  IconPlugConnected,
  type Icon,
} from '../../lib/icons'
import type { HealthAreaId, HealthAreaState } from '../../api/health'

export const AREAS: Record<HealthAreaId, { label: MessageDescriptor; icon: Icon }> = {
  library: { label: msg`Library`, icon: IconBooks },
  files: { label: msg`Files`, icon: IconFileZip },
  storage: { label: msg`Storage`, icon: IconDatabase },
  connections: { label: msg`Connections`, icon: IconPlugConnected },
  downloads: { label: msg`Downloads`, icon: IconDownload },
  jobs: { label: msg`Jobs`, icon: IconClockPlay },
}

export const AREA_STATES: Record<HealthAreaState, { label: MessageDescriptor; icon: Icon; color: string }> = {
  fine: { label: msg({ message: 'Fine', comment: 'State of one part of the server on the Health page' }), icon: IconCircleCheck, color: 'var(--ok)' },
  look: {
    label: msg({ message: 'Look', comment: 'State of one part of the server on the Health page: something there wants a look' }),
    icon: IconAlertTriangle,
    color: 'var(--warn)',
  },
  broken: { label: msg({ message: 'Broken', comment: 'State of one part of the server on the Health page' }), icon: IconAlertOctagon, color: 'var(--danger)' },
  hold: { label: msg`On hold`, icon: IconPlayerPause, color: 'var(--ink-3)' },
  unchecked: { label: msg`Not checked`, icon: IconClock, color: 'var(--ink-3)' },
}
