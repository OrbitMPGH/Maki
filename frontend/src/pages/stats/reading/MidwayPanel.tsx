import type { ReactNode } from 'react'
import { useLingui } from '@lingui/react/macro'
import type { MidwaySeriesDto } from '../../../api/stats'
import { SkeletonRows } from '../../../components/ui/ListState'
import { Panel } from '../../../components/ui/Panel'
import { PanelTitle } from '../../../components/ui/PanelTitle'
import { IconBookmark } from '../../../lib/icons'
import { MidwayList } from '../MidwayList'

/** The series read partway. `items` is undefined while they load; `failed` takes the place of the list. */
export function MidwayPanel({ items, failed }: { items: MidwaySeriesDto[] | undefined; failed?: ReactNode }) {
  const { t } = useLingui()
  return (
    <Panel p="md">
      <PanelTitle icon={IconBookmark}>{t`Mid-way`}</PanelTitle>
      {failed ??
        (items ? (
          <MidwayList items={items} emptyText={t`Nothing sits half read right now.`} />
        ) : (
          <SkeletonRows rows={3} height={40} />
        ))}
    </Panel>
  )
}
