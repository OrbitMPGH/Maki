import { Button } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { IconCircleCheck } from '../../lib/icons'
import { SeriesHint } from './SeriesHint'

export function CompleteHint({ leftOut, onComplete, onDismiss }:  { leftOut: number; onComplete: () => void; onDismiss: () => void }) {
  const { t } = useLingui()
  return (
    <SeriesHint
      icon={IconCircleCheck} dismissLabel={t`Not yet`} onDismiss={onDismiss}
      actions={ <Button size="compact-sm" variant="subtle" onClick={onComplete}><Trans>Mark completed</Trans></Button>}
    >
      {leftOut > 0 ? (
        <Plural
          value={leftOut}
          one="You've read every chapter you kept. # chapter was left out. Done with this series?"
          other="You've read every chapter you kept. # chapters were left out. Done with this series?"
        />
      ) : (<Trans>You've read every chapter. Done with this series?</Trans>)}
    </SeriesHint>
  )
}
