import { useState, type ReactNode, type Ref } from 'react'
import { Button, Text, Textarea, UnstyledButton } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { msg } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { useRequestReasons, type SeriesRequest } from '../../api/requests'
import { DrillBack, DrillRow } from '../../components/ui/DrillPanel'
import { useLabel } from '../../i18n-context'
import { IconHourglass } from '../../lib/icons'
import { useShownInline } from '../../lib/inlineErrors'
import type { ReasonKey } from './decide'

const REASONS: { key: ReasonKey | 'none'; label: MessageDescriptor }[] = [
  { key: 'onlyRaws', label: msg`Only raws exist` },
  { key: 'noRoom', label: msg`No room right now` },
  { key: 'notForUs', label: msg`Not for this library` },
  { key: 'haveIt', label: msg`Already have it` },
  { key: 'none', label: msg`No reason` },
]

/** The no, with the reason whoever asked will read, and the way to put it off instead. */
export function SayNo({
  request,
  names,
  backRef,
  problem,
  busy,
  onBack,
  onNo,
  onLater,
}: {
  request: SeriesRequest
  names: string
  backRef: Ref<HTMLButtonElement>
  problem: ReactNode
  busy: 'no' | 'later' | null
  onBack: () => void
  onNo: (reason: string | null) => void
  onLater: () => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const reasons = useRequestReasons(request.id, true)
  // Without the ready-made sentences the field is there to write one.
  useShownInline(reasons.error)
  const [picked, setPicked] = useState<ReasonKey | 'none' | null>(null)
  // One draft per reason, so looking at another one doesn't lose what was typed.
  const [drafts, setDrafts] = useState<Partial<Record<ReasonKey | 'own', string>>>({})
  const silent = picked === 'none'
  const slot = picked === null || picked === 'none' ? 'own' : picked
  const text = drafts[slot] ?? (slot === 'own' ? '' : reasons.data?.[slot]) ?? ''

  return (
    <>
      <DrillBack ref={backRef} title={<Trans>Say no to {names}</Trans>} onBack={onBack} />
      <div className="requests-page">
        <div className="requests-reasons" role="group" aria-label={t`Reason`}>
          {REASONS.map(({ key, label }) => (
            <UnstyledButton
              key={key}
              className="requests-reason"
              aria-pressed={picked === key}
              disabled={busy !== null}
              onClick={() => setPicked(picked === key ? null : key)}
            >
              {renderLabel(label)}
            </UnstyledButton>
          ))}
        </div>
        {silent ? (
          <Text size="xs" c="var(--ink-3)" className="mv-fade">
            <Trans>The answer goes out without a reason.</Trans>
          </Text>
        ) : (
          <Textarea
            aria-label={t`Reason`}
            placeholder={t`Shown to whoever asked`}
            value={text}
            onChange={(event) => {
              const { value } = event.currentTarget
              setDrafts((all) => ({ ...all, [slot]: value }))
            }}
            disabled={busy !== null}
            autosize
            minRows={2}
            maxRows={8}
          />
        )}
        <div className="requests-later">
          <DrillRow
            icon={IconHourglass}
            chevron={false}
            label={
              <>
                <span className="requests-later-name">
                  <Trans>Keep it for later</Trans>
                </span>
                <span className="drill-choice-hint">
                  <Trans>The answer is "Not yet", and it comes back to you in a month.</Trans>
                </span>
              </>
            }
            disabled={busy !== null}
            onClick={onLater}
          />
        </div>
        {problem}
        <div className="requests-buttons">
          <Button variant="default" disabled={busy !== null} onClick={onBack}>
            <Trans>Cancel</Trans>
          </Button>
          <Button
            color="var(--danger-fill)"
            loading={busy === 'no'}
            disabled={busy === 'later' || (!silent && text.trim() === '')}
            onClick={() => onNo(silent ? null : text.trim())}
          >
            <Trans>Say no</Trans>
          </Button>
        </div>
      </div>
    </>
  )
}
