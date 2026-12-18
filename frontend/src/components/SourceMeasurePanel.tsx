import { Button, Group, Loader, Progress, Text, Tooltip } from '@mantine/core'
import { IconArrowsMerge, IconCheck, IconRuler } from '../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import type { FoldCheckSnapshot, ScoutSourceProgress, SourceOrderDto } from '../api/upgrades'
import { StatusDot } from './ui/StatusDot'
import { Callout } from './ui/Callout'

/** Why a source could not be sampled, in words. */
function useProblemText() {
  const { t } = useLingui()
  return (progress: ScoutSourceProgress, needsFlareSolverr: boolean) => {
    if (progress.state === 'skipped') return t`This source lists none of the sampled chapters.`
    if (progress.problem === 'cooldown') return t`This source is rate-limiting Maki right now. Try again later.`
    if (needsFlareSolverr) return t`This source needs FlareSolverr. Check it is set up in Settings.`
    return t`This source did not serve the sampled pages. It may be down or have changed.`
  }
}

/** The Quality cell of one source while it is being measured, or when its measurement failed. */
export function ScoutCell({ progress, needsFlareSolverr }: { progress: ScoutSourceProgress; needsFlareSolverr: boolean }) {
  const problemText = useProblemText()
  const { done, planned } = progress
  if (progress.state === 'waiting') {
    return (
      <Text size="xs" c="var(--ink-3)">
        <Trans>Waiting</Trans>
      </Text>
    )
  }
  if (progress.state === 'measuring') {
    return (
      <Group gap={6} wrap="nowrap">
        <Loader size={12} />
        <Text size="xs" c="var(--ink-2)" style={{ whiteSpace: 'nowrap' }}>
          <Trans>
            Measuring {done}/{planned}
          </Trans>
        </Text>
      </Group>
    )
  }
  return (
    <Tooltip label={problemText(progress, needsFlareSolverr)} withArrow multiline w={260}>
      <StatusDot tone={progress.state === 'skipped' ? 'neutral' : 'danger'}>
        {progress.state === 'skipped' ? <Trans>Not sampled</Trans> : <Trans>Couldn't sample</Trans>}
      </StatusDot>
    </Tooltip>
  )
}

/** Shown above the source table while Maki checks and merges split chapters in the background. */
export function FoldCheckProgress({ foldCheck }: { foldCheck: FoldCheckSnapshot }) {
  const { t } = useLingui()
  const parts: string[] = []
  if (foldCheck.phase === 'counting') {
    parts.push(
      foldCheck.counted > 0
        ? plural(foldCheck.counted, { one: 'Counting pages (# chapter checked)', other: 'Counting pages (# chapters checked)' })
        : t`Counting pages across split chapters…`,
    )
  } else if (foldCheck.phase === 'comparing') {
    parts.push(
      foldCheck.hashed > 0
        ? plural(foldCheck.hashed, { one: 'Comparing pages (# chapter checked)', other: 'Comparing pages (# chapters checked)' })
        : t`Comparing pages to confirm matches…`,
    )
  } else {
    parts.push(t`Merging confirmed split chapters…`)
  }
  if (foldCheck.folded > 0) {
    parts.push(plural(foldCheck.folded, { one: '# split chapter merged so far', other: '# split chapters merged so far' }))
  }

  return (
    <Callout tone="info" role="status" icon={IconArrowsMerge} mt="sm" mb="sm">
      <Text size="sm" fw={500}>
        <Trans>Merging split chapters…</Trans>
      </Text>
      {/* Indeterminate: the text above and below says what is happening, so the bar stays out of the tree. */}
      <Progress value={100} mt={6} mb={4} animated aria-hidden />
      <Text size="xs" c="var(--ink-3)">
        {parts.join(' · ')}
      </Text>
    </Callout>
  )
}

/** Shown above the source table while a measurement runs. */
export function MeasureProgress({ order }: { order: SourceOrderDto }) {
  const { t } = useLingui()
  const scout = order.scout!
  const sources = scout.sources.filter((s) => s.state !== 'skipped').length
  const chapters = scout.chapters.join(', ')
  const done = scout.done
  const probes = scout.probes
  return (
    <Callout tone="info" role="alert" icon={IconRuler} mt="sm" mb="sm">
      <Text size="sm" fw={500}>
        {plural(sources, {
          one: `Measuring # source on chapters ${chapters}`,
          other: `Measuring # sources on chapters ${chapters}`,
        })}
      </Text>
      <Progress value={probes > 0 ? (done / probes) * 100 : 0} mt={6} mb={4} animated aria-label={t`Measuring progress`} />
      <Text size="xs" c="var(--ink-3)">
        <Trans>
          {done} of {probes} chapter samples.
        </Trans>
      </Text>
    </Callout>
  )
}

/**
 * Shown once a measurement finishes, until dismissed: what was measured, what failed, and, when the
 * measured order would start with a different source than downloads use now, the two ways to adopt it.
 */
export function MeasureResult({
  order,
  label,
  needsFlareSolverr,
  busy,
  onUseQuality,
  onReorder,
  onDismiss,
}: {
  order: SourceOrderDto
  label: (mappingId: number) => string
  needsFlareSolverr: (mappingId: number) => boolean
  /** Which of the two adopt actions is running, so only its button shows pending. */
  busy: 'quality' | 'reorder' | null
  onUseQuality: () => void
  onReorder: () => void
  onDismiss: () => void
}) {
  const { t } = useLingui()
  const problemText = useProblemText()
  const scout = order.scout!
  const measured = scout.sources.filter((s) => s.state === 'done').length
  const total = scout.sources.length
  const failed = scout.sources.filter((s) => s.state === 'failed' || s.state === 'skipped')
  const best = order.qualityOrder[0]
  const current = order.order.find((id) => order.qualityOrder.includes(id))
  const bestName = best != null ? label(best) : ''
  const currentName = current != null ? label(current) : ''
  const differs = order.mode === 'manual' && best != null && current != null && best !== current

  return (
    <Callout
      tone={measured > 0 ? 'ok' : 'warn'}
      role="alert"
      icon={measured > 0 ? IconCheck : IconRuler}
      closeLabel={t`Dismiss`}
      onClose={onDismiss}
      mt="sm"
      mb="sm"
    >
      <Text size="sm" fw={500}>
        {plural(total, { one: `Measured ${measured} of # source`, other: `Measured ${measured} of # sources` })}
      </Text>
      {measured === 0 ? (
        <Text size="sm" mt={4}>
          <Trans>Nothing could be measured, so the download order is unchanged.</Trans>
        </Text>
      ) : differs ? (
        <Text size="sm" mt={4}>
          <Trans>
            By measured quality, downloads would try {bestName} first. With manual priority, {currentName} goes
            first now.
          </Trans>
        </Text>
      ) : order.mode === 'quality' ? (
        <Text size="sm" mt={4}>
          {failed.length > 0 ? (
            <Trans>Downloads now try {bestName} first. Sources that could not be measured are tried last.</Trans>
          ) : (
            <Trans>Downloads now try {bestName} first.</Trans>
          )}
        </Text>
      ) : (
        <Text size="sm" mt={4}>
          <Trans>{bestName} is already tried first, so nothing needs to change.</Trans>
        </Text>
      )}
      {failed.map((s) => (
        <Text key={s.mappingId} size="xs" c="var(--ink-3)" mt={4}>
          {label(s.mappingId)}: {problemText(s, needsFlareSolverr(s.mappingId))}
        </Text>
      ))}
      {measured > 0 && differs && (
        <Group gap="xs" mt="sm">
          <Button size="xs" onClick={onUseQuality} loading={busy === 'quality'} disabled={busy === 'reorder'}>
            <Trans>Use best quality first</Trans>
          </Button>
          <Tooltip
            label={<Trans>Keep manual priority, but renumber it to follow the measured order.</Trans>}
            withArrow
            multiline
            w={240}
          >
            <Button
              size="xs"
              variant="default"
              onClick={onReorder}
              loading={busy === 'reorder'}
              disabled={busy === 'quality'}
            >
              <Trans>Reorder priority to match</Trans>
            </Button>
          </Tooltip>
          <Button size="xs" variant="subtle" color="var(--neutral)" onClick={onDismiss}>
            <Trans>Keep as is</Trans>
          </Button>
        </Group>
      )}
    </Callout>
  )
}
