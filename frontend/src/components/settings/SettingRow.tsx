import '../../styles/settings.css'
import {
  cloneElement,
  isValidElement,
  useContext,
  useId,
  useLayoutEffect,
  type ComponentType,
  type ReactElement,
  type ReactNode,
  type Ref,
} from 'react'
import { UnstyledButton, VisuallyHidden } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { Link } from 'react-router-dom'
import { IconChevronDown, IconChevronRight } from '../../lib/icons'
import { SettingsFocusContext, useFocusMark } from '../../pages/settings/newSettings'
import { MarkedText } from './MarkedText'
import { NewSettingPill } from './NewSettingPill'
import { SaveCue, saveCueSays } from './SaveCue'
import { SettingsAwayContext } from './settingsPlace'
import { useCutTip } from './useCutTip'
import type { SaveCueState } from './useInstantSave'

type IconComponent = ComponentType<{ size?: number; className?: string; 'aria-hidden'?: boolean }>

/** What the row gives its control. A single element gets these by itself; spread them from a function. */
export interface SettingControlProps {
  id: string
  'aria-labelledby': string
  disabled?: boolean
}

interface SettingRowBase {
  icon?: IconComponent
  label: ReactNode
  /** One sentence, and only when it adds a consequence or a limit. */
  hint?: ReactNode
  /** From `useInstantSave`. Leave it out for a field that waits for the card's Save. */
  cue?: SaveCueState
  /** The value is not the default. Only where the frontend knows the default. */
  changed?: boolean
  onReset?: () => void
  /** `true` while the value loads; a sentence when something else rules it out, shown in place of the hint. */
  disabled?: ReactNode
  /**
   * Registry id of a control that is searchable by its own name (an entry with `within`). The row
   * then carries the `setting-{id}` anchor, the New pill and the New tab's mark.
   */
  settingId?: string
  /** A line of its own under all of it, such as a bar for what the value says. */
  below?: ReactNode
}

interface ControlRow extends SettingRowBase {
  /** The switch, select, number or segmented control, without a label of its own. */
  control: ReactElement | ((props: SettingControlProps) => ReactNode)
}

interface ValueRow extends SettingRowBase {
  /** The current value, on a row that opens a page, a panel or a window. */
  value: ReactNode
  onOpen?: () => void
  to?: string
  /** For a row whose content opens in place under it: whether it is open. Its chevron then points down. */
  expanded?: boolean
  /** The id of that content. */
  opens?: string
  /** The button that opens it, so closing can hand focus back (`useDrillPages`' `rowRef`). */
  ref?: Ref<HTMLButtonElement>
  /** A switch of the row's own after its chevron, for a page whose first setting turns the rest on. `cue` is its. */
  aside?: (props: SettingControlProps) => ReactNode
}

const FOCUSABLE = 'input:not(:disabled), button:not(:disabled), [tabindex="0"]'

/**
 * One setting: what it is on the left, its control on the right. The one way to place a single
 * control in Settings. Sits in `SettingsRows`, in a section with `panelProps={{ p: 0 }}`, and may
 * share that list with `SettingsRow`, which is an item of a list (a tracker, a connection) and not
 * a setting. Fields that only make sense together stay a form, label over field.
 *
 * The row keeps its height whatever the save says: beside the control when there is room, and on a
 * narrow row where the hint stands.
 */
export function SettingRow(props: ControlRow | ValueRow) {
  const { icon: Icon, hint, cue, changed, onReset, disabled, settingId, below } = props
  const uid = useId()
  const labelId = `${uid}-label`
  const hintId = `${uid}-hint`
  const noteId = `${uid}-note`
  const controlId = `${uid}-control`
  const mark = useFocusMark(settingId ?? '')
  const query = useContext(SettingsFocusContext)?.query
  const label = query && typeof props.label === 'string' ? <MarkedText text={props.label} query={query} /> : props.label
  const asideId = `${uid}-aside`
  const away = useContext(SettingsAwayContext)
  const said = saveCueSays(cue)
  const reason = typeof disabled === 'boolean' ? undefined : disabled
  const shownHint = reason ?? hint
  const describedBy = [shownHint != null && hintId, said === 'note' && noteId].filter(Boolean).join(' ')

  // Mantine's inputs drop an aria-describedby passed as a prop, so it is set on the element itself.
  useLayoutEffect(() => {
    const el = document.getElementById(controlId)
    if (describedBy) el?.setAttribute('aria-describedby', describedBy)
    else el?.removeAttribute('aria-describedby')
  })

  /** A label only reaches a single field by itself; a group takes focus on its current choice. */
  const focusControl = () => {
    const el = document.getElementById(asideId) ?? document.getElementById(controlId)
    const target = !el || el.matches('input, select, textarea, button, a')
      ? el
      : (el.querySelector<HTMLElement>('input:checked:not(:disabled)') ?? el.querySelector<HTMLElement>(FOCUSABLE))
    target?.focus({ preventScroll: true })
  }

  return (
    <div
      className="settings-row setting-row"
      id={settingId && !away ? `setting-${settingId}` : undefined}
      data-disabled={disabled ? true : undefined}
      {...mark}
    >
      {Icon && <Icon size={16} className="setting-row-icon" aria-hidden />}
      <div
        className="setting-row-text"
        data-lone={shownHint == null || undefined}
        data-cue={cue ? true : undefined}
        data-said={said}
      >
        <div className="setting-row-line">
          {'control' in props ? (
            <label
              className="setting-row-label"
              id={labelId}
              htmlFor={controlId}
              onClick={() => {
                const el = document.getElementById(controlId)
                if (el && !el.matches('input, select, textarea, button')) focusControl()
              }}
            >
              {label}
            </label>
          ) : (
            <OpenButton row={{ ...props, label }} id={controlId} labelId={labelId} />
          )}
          {settingId && <NewSettingPill id={settingId} />}
          {onReset && <Reset shown={Boolean(changed)} disabled={Boolean(disabled)} labelId={labelId} onReset={onReset} />}
        </div>
        {shownHint != null && (
          <div className="setting-row-hint" id={hintId}>
            {shownHint}
          </div>
        )}
        {cue && <SaveCue cue={cue} noteId={noteId} onActed={() => requestAnimationFrame(focusControl)} />}
      </div>
      {'control' in props ? (
        <div className="setting-row-control">
          {renderControl(props.control, { id: controlId, 'aria-labelledby': labelId, ...(disabled ? { disabled: true } : {}) })}
        </div>
      ) : (
        <>
          <OpenValue value={props.value} expanded={props.expanded} id={`${controlId}-value`} openId={controlId} />
          {props.aside && <div className="setting-row-aside">{props.aside({ id: asideId, 'aria-labelledby': labelId })}</div>}
        </>
      )}
      {below != null && <div className="setting-row-below">{below}</div>}
    </div>
  )
}

function renderControl(control: ControlRow['control'], props: SettingControlProps) {
  if (typeof control === 'function') return control(props)
  return isValidElement<SettingControlProps>(control) ? cloneElement(control, props) : control
}

/** Named by its label and its value. Its hit area is the whole row (`::after`). */
function OpenButton({ row, id, labelId }: { row: ValueRow; id: string; labelId: string }) {
  const name = { id, 'aria-labelledby': `${labelId} ${id}-value`, className: 'setting-row-label setting-row-open' }
  if (row.to && !row.disabled) {
    return (
      <Link to={row.to} {...name}>
        <span id={labelId}>{row.label}</span>
      </Link>
    )
  }
  return (
    <UnstyledButton
      ref={row.ref}
      disabled={Boolean(row.disabled)}
      onClick={row.onOpen}
      aria-expanded={row.expanded}
      aria-controls={row.expanded === undefined ? undefined : row.opens}
      {...name}
    >
      <span id={labelId}>{row.label}</span>
    </UnstyledButton>
  )
}

function OpenValue({ value, expanded, id, openId }: { value: ReactNode; expanded?: boolean; id: string; openId: string }) {
  const ref = useCutTip<HTMLSpanElement>(undefined)
  return (
    // Above the button's hit area, so a cut value can show its tooltip; a press goes on to the button.
    <span className="setting-row-value" onClick={() => document.getElementById(openId)?.click()}>
      <span className="setting-row-value-text" id={id} ref={ref}>
        {value}
      </span>
      {expanded === undefined ? (
        <IconChevronRight size={16} className="setting-row-chevron" aria-hidden />
      ) : (
        <IconChevronDown size={16} className="setting-row-chevron" data-open={expanded || undefined} aria-hidden />
      )}
    </span>
  )
}

/** Keeps its place while the value is the default, so a label never wraps because of it. */
function Reset({
  shown,
  disabled,
  labelId,
  onReset,
}: {
  shown: boolean
  disabled: boolean
  labelId: string
  onReset: () => void
}) {
  const { t } = useLingui()
  const id = useId()
  return (
    <span className="setting-row-changed" data-shown={shown || undefined}>
      <span className="setting-row-dot" aria-hidden />
      {shown && <VisuallyHidden>{t`Changed`}</VisuallyHidden>}
      <UnstyledButton
        id={id}
        className="setting-row-reset"
        aria-labelledby={`${id} ${labelId}`}
        disabled={!shown || disabled}
        onClick={onReset}
      >
        <Trans>Reset</Trans>
      </UnstyledButton>
    </span>
  )
}
