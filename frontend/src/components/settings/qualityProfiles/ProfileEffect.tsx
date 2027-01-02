import type { ReactNode } from 'react'
import { Skeleton } from '@mantine/core'
import { plural } from '@lingui/core/macro'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import type { UpgradePreviewDto, UpgradePreviewExampleDto, UpgradeSettings, useUpgradePreview } from '../../../api/upgrades'
import { chapterLabel, formatNumber } from '../../../format'
import { IconArrowRight } from '../../../lib/icons'
import { ListError } from '../../ui/ListState'
import { SeriesLine } from '../../ui/SeriesLine'
import { StatusDot } from '../../ui/StatusDot'
import { effectTime } from './effectTime'
import { KindBadge } from './KindBadge'

export interface Effect {
  preview: ReturnType<typeof useUpgradePreview>
  upgradesEnabled: boolean
  untilScore: number
  settings: UpgradeSettings | undefined
}

/** The one sentence of it, for the bar over Save on a phone. */
export function ProfileEffectLine({ preview: { data, stale, isError }, upgradesEnabled }: Effect) {
  if (!upgradesEnabled) return <Trans>Maki keeps the first copy.</Trans>
  if (!data) return isError ? <Trans>Couldn't count your files</Trans> : <Skeleton h={14} w={190} radius="sm" />
  if (data.toGo === 0) return <Trans>Nothing would be replaced</Trans>
  const files = plural(data.toGo, { one: '# file', other: '# files' })
  return (
    <span className="quality-effect-numbers" data-stale={stale || undefined}>
      <Trans>
        <strong>{files}</strong> would be replaced
      </Trans>
    </span>
  )
}

/** What the profile would do with these choices, before they are saved. */
export function ProfileEffect(effect: Effect) {
  const { t } = useLingui()
  const { preview, upgradesEnabled } = effect
  let body: ReactNode
  if (!upgradesEnabled) {
    body = (
      <p className="quality-effect-lead">
        <Trans>Upgrades are off. Maki keeps the first copy.</Trans>
      </p>
    )
  } else if (preview.data) {
    body = <Numbers {...effect} data={preview.data} />
  } else if (preview.isError) {
    body = (
      <ListError
        title={t`Couldn't count your files`}
        error={preview.error}
        onRetry={() => void preview.refetch()}
        retrying={preview.isFetching}
      />
    )
  } else {
    body = (
      <div className="quality-effect-wait delayed-fallback" aria-busy>
        <Skeleton h={26} w={130} radius="sm" />
        <Skeleton h={14} radius="sm" />
        <Skeleton h={8} radius="xl" />
        <Skeleton h={14} w={180} radius="sm" />
      </div>
    )
  }
  return (
    <>
      <h3 className="quality-effect-title">
        <Trans>With these choices</Trans>
      </h3>
      {body}
    </>
  )
}

function Numbers({ data, preview: { stale }, untilScore, settings }: Effect & { data: UpgradePreviewDto }) {
  const { seriesCount, goodEnough, toGo, keptUnknown, trusted, unmeasured, examples } = data
  const kept = keptUnknown + trusted + unmeasured
  const all = goodEnough + toGo + kept
  const perNight = settings?.maxPerDay ?? 0
  const time = toGo > 0 && perNight > 0 ? effectTime(toGo, perNight) : null
  const good = formatNumber(goodEnough)
  const left = formatNumber(toGo)
  return (
    <div className="quality-effect-numbers" data-stale={stale || undefined}>
      {seriesCount === 0 && (
        <p className="quality-effect-unused">
          <strong>
            <Trans>No series uses this profile yet.</Trans>
          </strong>{' '}
          <Trans>As the default it would do this.</Trans>
        </p>
      )}
      {all === 0 ? (
        <p className="quality-effect-lead">
          <Trans>There are no files to count yet.</Trans>
        </p>
      ) : (
        <>
          <div role="status">
            <p className="quality-effect-figure figure">
              {toGo > 0 ? <Plural value={toGo} one="# file" other="# files" /> : <Trans>Nothing to replace</Trans>}
            </p>
            {toGo > 0 && (
              <p className="quality-effect-lead">
                <Trans>would be replaced when a better copy turns up.</Trans>
              </p>
            )}
          </div>
          <span className="quality-effect-parts" aria-hidden>
            <span data-part="good" style={{ flexGrow: goodEnough }} />
            <span data-part="left" style={{ flexGrow: toGo }} />
            <span data-part="kept" style={{ flexGrow: kept }} />
          </span>
          <div className="quality-effect-legend">
            <StatusDot tone="ok">
              <Trans>{good} good enough</Trans>
            </StatusDot>
            <StatusDot tone="info">
              <Trans>{left} to go</Trans>
            </StatusDot>
            {keptUnknown > 0 && (
              <StatusDot tone="neutral">
                <Plural value={keptUnknown} one="# unknown file stays" other="# unknown files stay" />
              </StatusDot>
            )}
            {trusted > 0 && (
              <StatusDot tone="neutral">
                <Plural value={trusted} one="# protected file stays" other="# protected files stay" />
              </StatusDot>
            )}
            {unmeasured > 0 && (
              <StatusDot tone="neutral">
                <Plural value={unmeasured} one="# file not measured yet" other="# files not measured yet" />
              </StatusDot>
            )}
          </div>
          {examples.length > 0 && (
            <div className="quality-effect-examples">
              <h4 className="quality-effect-sub">
                <Trans>For example</Trans>
              </h4>
              {examples.map((example) => (
                <Example key={example.seriesId} example={example} untilScore={untilScore} />
              ))}
            </div>
          )}
          {settings && !settings.enabled ? (
            <p className="quality-effect-lead">
              <Trans>The daily scan is off, so nothing is replaced until you turn it on.</Trans>
            </p>
          ) : (
            time && (
              <p className="quality-effect-lead">
                <Trans>
                  At {perNight} a night this takes about {time}.
                </Trans>
              </p>
            )
          )}
        </>
      )}
    </div>
  )
}

function Example({ example, untilScore }: { example: UpgradePreviewExampleDto; untilScore: number }) {
  const { t } = useLingui()
  const { tier, target, chapterNumber, chapterTitle } = example
  const score = formatNumber(example.score)
  const until = formatNumber(untilScore)
  return (
    <SeriesLine
      className="quality-effect-example"
      link={false}
      coverUrl={example.coverUrl}
      title={example.seriesTitle}
      titleLines={1}
      meta={[chapterNumber === null ? (chapterTitle ?? t`One-shot`) : chapterLabel(chapterNumber)]}
    >
      <span className="quality-effect-swap">
        <KindBadge tier={tier} />
        {target ? (
          <>
            <IconArrowRight size={13} aria-hidden />
            <KindBadge tier={target} />
          </>
        ) : (
          <Trans>
            scores {score} of {until}
          </Trans>
        )}
      </span>
    </SeriesLine>
  )
}
