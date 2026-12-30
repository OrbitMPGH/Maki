import { Anchor, Button } from '@mantine/core'
import { Link } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import type { SeriesRequest } from '../../api/requests'
import { MetaList } from '../../components/ui/MetaList'
import { Panel } from '../../components/ui/Panel'
import { Thumb } from '../../components/ui/Thumb'
import { formatDate } from '../../format'
import type { Answer } from './decide'
import { useAnswerText } from './useAnswerText'

/** The one line a card folds into once it is answered. */
export function AnsweredLine({
  answer,
  now,
  undoing,
  onUndo,
}: {
  answer: Answer
  /** The request as it stands now, for one another admin answered. */
  now: SeriesRequest | undefined
  undoing: boolean
  onUndo: () => void
}) {
  const { t } = useLingui()
  const textOf = useAnswerText()
  const { request, kind, result } = answer
  const { title } = request
  const seriesId = kind === 'yes' ? result?.seriesId : null
  const by = now?.resolvedBy
  const detail =
    kind === 'no'
      ? result?.resolutionNote
      : kind === 'later' && result?.returnsAt
        ? t`Back on ${formatDate(result.returnsAt)}`
        : kind === 'taken'
          ? !now
            ? t`The request is gone`
            : now.status === 'Approved' && by
              ? t`Approved by ${by}`
              : now.status === 'Rejected' && by
                ? t`Rejected by ${by}`
                : null
          : null

  return (
    <Panel p="xs" className={kind === 'yes' ? 'requests-line mv-tint' : 'requests-line'} data-reflow={`answer:${request.id}`} data-answer={request.id} tabIndex={-1}>
      <Thumb src={request.coverUrl} aria-hidden />
      <div className="requests-line-text">
        <div className="requests-line-main">{textOf(answer)}</div>
        <MetaList inline className="requests-line-sub" items={[title, detail]} />
      </div>
      {seriesId != null && (
        <Anchor component={Link} to={`/series/${seriesId}`} size="sm" aria-label={t`Open ${title}`} className="requests-line-end">
          <Trans>Open series</Trans>
        </Anchor>
      )}
      {kind === 'later' && (
        <Button size="xs" variant="default" loading={undoing} onClick={onUndo} aria-label={t`Undo: ${title}`} className="requests-line-end">
          <Trans>Undo</Trans>
        </Button>
      )}
    </Panel>
  )
}
