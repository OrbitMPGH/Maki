import { useLingui } from '@lingui/react/macro'
import type { SeriesRequest } from '../../api/requests'
import { ProgressBar } from '../../components/ui/ProgressBar'
import { formatNumber } from '../../format'
import { IconCheck } from '../../lib/icons'
import { goalOf, type RequestStage } from './track'

interface Step {
  key: string
  label: string
  tip?: string
}

/** Asked, Approved, Downloading, Ready: green is done, blue is where it stands. */
export function RequestTrack({
  request: r,
  stage,
}: {
  request: SeriesRequest
  stage: Extract<RequestStage, 'waiting' | 'approving' | 'coming' | 'ready'>
}) {
  const { t } = useLingui()
  const at = { waiting: 0, approving: 1, coming: 2, ready: 3 }[stage]
  const goal = goalOf(r)
  const have = formatNumber(r.have ?? 0)
  const total = formatNumber(goal)
  const { resolvedBy } = r

  const steps: Step[] = [
    { key: 'asked', label: at === 0 ? t`Waiting` : t`Asked` },
    {
      key: 'approved',
      label: at === 1 ? t`Approval in progress` : t`Approved`,
      tip: at > 1 && resolvedBy ? t`Approved by ${resolvedBy}` : undefined,
    },
    {
      key: 'coming',
      label:
        at !== 2 ? (at > 2 ? t`Downloaded` : t`Downloading`) : goal > 0 ? t`Downloading, ${have} of ${total}` : t`No chapters yet`,
    },
    { key: 'ready', label: t`Ready` },
  ]

  return (
    <>
      <ol className="request-track" aria-label={t`Progress of this request`}>
        {steps.map((step, i) => {
          const done = i < at || stage === 'ready'
          return (
            <li key={step.key} data-state={done ? 'done' : i === at ? 'now' : 'next'} aria-current={i === at ? 'step' : undefined}>
              <span className="request-track-dot" aria-hidden>
                {done && <IconCheck size={13} />}
              </span>
              {i < steps.length - 1 && (
                <ProgressBar
                  className="request-track-bar"
                  kind={i < at ? 'disk' : 'working'}
                  value={i < at ? 1 : i === at && stage === 'coming' ? (r.have ?? 0) : 0}
                  max={i === at && goal > 0 ? goal : 1}
                  moving={i === at && (r.waiting ?? 0) > 0}
                  size={3}
                />
              )}
              <span className="request-track-label" data-tip={step.tip}>
                {step.label}
              </span>
            </li>
          )
        })}
      </ol>
      {/* On a narrow row only this one is left of the words. */}
      <span className="request-track-now" aria-hidden>
        {steps[at].label}
      </span>
    </>
  )
}
