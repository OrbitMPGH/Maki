import { Badge } from '@mantine/core'
import { Trans } from '@lingui/react/macro'
import { useIsNewSetting } from '../../pages/settings/newSettings'

export function NewSettingPill({ id }: { id: string }) {
  if (!useIsNewSetting(id)) return null
  return <Badge size="sm" variant="light" color="var(--brand)" className="new-setting-pill"><Trans context="recently added setting">New</Trans></Badge>
}
