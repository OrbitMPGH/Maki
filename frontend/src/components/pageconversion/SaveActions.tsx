import { DefBtn } from '@/components/ui/Text'
import { useState } from 'react'
import { Button, Group, Text } from '@mantine/core'
import { okToast } from '@/lib/toast'
import { Trans } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import {
  colourTargetOf, sameTarget, usePausePageConversion, useSavePageConversionPlan, useStartPageConversion, type PageConversionRule,
  type PageConversionSettings, type PageConversionStatus,
} from '@/api/pageConversion'
import { sameRules, toRuleDtos } from './ruleTemplates'
import { FormModal } from '../FormModal'

type Action = 'save' | 'start'

export function planChanged(
  value: PageConversionSettings,
  saved: PageConversionSettings,
  rules: readonly PageConversionRule[],
  savedRules: readonly PageConversionRule[],
): boolean {
  if (!sameRules(rules, savedRules)) return true
  if (!value.format || !saved.format) return !value.format !== !saved.format
  if (!sameTarget({ format: value.format, stop: value.stop }, { format: saved.format, stop: saved.stop })) return true
  const colour = colourTargetOf(value)
  const savedColour = colourTargetOf(saved)
  if (colour === null || savedColour === null ? colour !== savedColour : !sameTarget(colour, savedColour)) return true
  return value.pngLossless !== saved.pngLossless || (value.splitHeight ?? null) !== (saved.splitHeight ?? null)
}

export function SaveActions({ value, rules, changed, status, onDone }:  { value: PageConversionSettings; rules: PageConversionRule[]; changed: boolean; status: PageConversionStatus; onDone: () => void }) {
  const save = useSavePageConversionPlan()
  const start = useStartPageConversion()
  const pause = usePausePageConversion()
  const [asking, setAsking] = useState<Action | null>(null)
  const running = status.pass.state === 'running'
  const busy = save.isPending || start.isPending || pause.isPending
  const run = async (action: Action, withPass: 'leave' | 'pause' | 'restart') => {
    try {
      if (running && withPass !== 'leave') await pause.mutateAsync(undefined)
      await save.mutateAsync({ settings: value, rules: toRuleDtos(rules) })
      if (value.format && (withPass === 'restart' || (action === 'start' && !running))) { await start.mutateAsync(undefined) }
      okToast(now`Saved`)
      setAsking(null)
      onDone()
    } catch {
    }
  }
  const request = (action: Action) => {
    if (running && changed) setAsking(action)
    else void run(action, 'leave')
  }
  return (
    <>
      <Group gap="sm" justify="flex-end">
        <span data-tip={changed ? undefined : now`Nothing has changed yet`}>
          <Button variant={value.format ? 'default' : 'filled'} disabled={busy || !changed} onClick={() => request('save')}>
            {value.format ? <Trans>Save only</Trans> : <Trans>Save</Trans>}
          </Button>
        </span>
        {value.format && (<Button loading={busy && asking === null} disabled={busy} onClick={() => request('start')}><Trans>Save and start</Trans></Button>)}
      </Group>
      <FormModal opened={asking !== null} onClose={() => setAsking(null)} centered title={<Trans>Pause the running pass?</Trans>} gap={false} actions={<><DefBtn onClick={() => setAsking(null)}><Trans>Cancel</Trans></DefBtn>
          <DefBtn loading={busy} onClick={() => asking && void run(asking, 'pause')}><Trans>Save and pause</Trans></DefBtn>
          {value.format && (<Button loading={busy} onClick={() => asking && void run(asking, 'restart')}><Trans>Restart</Trans></Button>)}</>}>
        <Text size="sm">
          {value.format ? (
            <Trans>
              Save and pause saves the new plan and leaves the pass paused until you resume it in Settings. Restart
              saves it and runs the pass again under the new plan.
            </Trans>
          ) : (<Trans>Saving turns conversion off, so the pass stays paused. Files already converted stay converted.</Trans>)}
        </Text>
      </FormModal>
    </>
  )
}
