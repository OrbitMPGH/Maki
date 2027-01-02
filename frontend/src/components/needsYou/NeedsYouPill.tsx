import { type ReactNode } from 'react'
import { ActionIcon } from '@mantine/core'
import { plural } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import { Link } from 'react-router-dom'
import { useMayNeedYou, useNeedsYouSummary } from '../../api/needsYou'
import { IconAlertTriangle } from '../../lib/icons'
import { CountIndicator } from '../ui/CountIndicator'
import { Tooltip } from '../ui/Tooltip'
import { areaPage, describeNeedsYou } from './describe'
import { useNeedsYouWords } from './useNeedsYouWords'

/**
 * How many things wait for this person, on an icon in the top bar that leads to the worst of them. For anyone
 * something can wait for it is always there, so nothing in the bar moves when the answer comes or changes.
 */
export function NeedsYouPill(): ReactNode {
  const { t } = useLingui()
  const words = useNeedsYouWords()
  const { data } = useNeedsYouSummary()
  if (!useMayNeedYou()) return null

  const worst = data?.worst ?? null
  const needs = worst ? Math.max(1, data?.count ?? 0) : 0
  const { short, title, tone } = worst ? describeNeedsYou(worst, words) : { short: '', title: '', tone: null }
  const idle = data ? t`Nothing needs you` : t`Needs you`
  const things = plural(needs, { one: '# thing needs you', other: '# things need you' })
  return (
    <Tooltip label={worst ? title : idle}>
      <CountIndicator count={needs} tone={tone === 'danger' ? 'danger' : 'warn'}>
        <ActionIcon
          component={Link}
          to={(worst && areaPage(worst.area, words.admin)) ?? '/notifications'}
          variant="subtle"
          color="var(--neutral)"
          aria-label={worst ? `${t`${short}: ${title}`}. ${things}` : idle}
        >
          <IconAlertTriangle size={19} />
        </ActionIcon>
      </CountIndicator>
    </Tooltip>
  )
}
