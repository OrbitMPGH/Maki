import '../../styles/settings.css'
import { UnstyledButton } from '@mantine/core'
import { Trans } from '@lingui/react/macro'
import { IconCheck, IconClock, IconRefresh } from '../../lib/icons'
import { useCutTip } from './useCutTip'
import type { SaveCueState } from './useInstantSave'

/** Whether the cue has anything to show, and whether that includes a sentence. */
export function saveCueSays(cue: SaveCueState | undefined): 'note' | 'aside' | undefined {
  if (!cue) return undefined
  if (cue.phase === 'failed') return 'note'
  if (cue.phase === 'saving') return 'aside'
  if (cue.waitsForRestart) return 'note'
  return cue.phase === 'saved' ? 'aside' : undefined
}

/**
 * The answer beside a control that saves at once: Saved with Undo, or in red why it was not saved
 * with Retry. `SettingRow` places it; use it directly only beside something that is not a row, such
 * as a list whose order was dragged. Screen readers hear it from `useInstantSave`, not from here.
 */
export function SaveCue({
  cue,
  noteId,
  onActed,
}: {
  cue: SaveCueState
  noteId?: string
  /** After Undo or Retry, whose button goes away: put focus back on the control. */
  onActed?: () => void
}) {
  const said = saveCueSays(cue)
  const failed = cue.phase === 'failed'
  const { reason } = cue
  const noteRef = useCutTip<HTMLSpanElement>(undefined)
  if (!said) return null
  const act = (run: () => void) => () => {
    run()
    onActed?.()
  }
  return (
    <span
      className="save-cue"
      data-phase={cue.phase}
      onPointerEnter={cue.hold}
      onPointerLeave={cue.release}
      onFocus={cue.hold}
      onBlur={cue.release}
    >
      {said === 'note' && (
        <span className="save-cue-note" id={noteId} ref={noteRef}>
          {failed ? <Trans>Not saved. {reason}</Trans> : <Trans>Waits for a restart</Trans>}
        </span>
      )}
      <span className="save-cue-main">
        {cue.phase === 'saving' ? (
          <span className="save-cue-status" data-tone="quiet">
            <Trans>Saving</Trans>
          </span>
        ) : (
          !failed && (
            <span className="save-cue-status" data-tone={cue.waitsForRestart ? 'warn' : 'ok'}>
              {cue.waitsForRestart ? <IconClock size={13} aria-hidden /> : <IconCheck size={13} aria-hidden />}
              <Trans>Saved</Trans>
            </span>
          )
        )}
        {cue.undo && (
          <UnstyledButton className="save-cue-action" onClick={act(cue.undo)}>
            <Trans>Undo</Trans>
          </UnstyledButton>
        )}
        {cue.retry && (
          <UnstyledButton className="save-cue-action save-cue-retry" onClick={act(cue.retry)}>
            <IconRefresh size={13} aria-hidden />
            <Trans>Retry</Trans>
          </UnstyledButton>
        )}
      </span>
    </span>
  )
}
