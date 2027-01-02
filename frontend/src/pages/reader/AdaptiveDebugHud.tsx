import { useEffect, useState, useSyncExternalStore } from 'react'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { adaptiveDebug } from './adaptiveDebug'

/**
 * Floating opt-in HUD for debugging adaptive scrolling skips in live reading sessions.
 * Enabled with `localStorage['maki-adaptive-debug'] = '1'` or `?debugScroll=1`.
 */
export default function AdaptiveDebugHud() {
  const { t } = useLingui()
  const state = useSyncExternalStore(adaptiveDebug.subscribe, adaptiveDebug.getSnapshot, adaptiveDebug.getSnapshot)
  const [copied, setCopied] = useState(false)

  useEffect(() => {
    if (!state.enabled) return
    const onKey = (event: KeyboardEvent) => {
      if (event.altKey && event.shiftKey && event.key.toLowerCase() === 'd') {
        event.preventDefault()
        adaptiveDebug.markLastTurn()
        void adaptiveDebug.copyReport(20).then((ok) => {
          if (ok) {
            setCopied(true)
            window.setTimeout(() => setCopied(false), 1800)
          }
        })
      }
    }
    window.addEventListener('keydown', onKey, true)
    return () => window.removeEventListener('keydown', onKey, true)
  }, [state.enabled])

  if (!state.enabled) return null

  const last = state.lastTurn
  const outcome = last?.gutters?.framing?.outcome ?? (last?.step.reversing ? 'reverse' : last?.step.usedFallback ? 'fallback' : '')
  const delta = last ? Math.round(last.step.plannedDelta) : 0
  const arrow = last ? (last.direction > 0 ? '↓' : '↑') : ''
  const flags = last?.flags.filter((flag) => flag !== 'USER_MARKED') ?? []
  const hasAlert = state.flaggedCount > 0 || Boolean(last?.settled?.skippedHasContent)

  const handleMarkAndCopy = () => {
    adaptiveDebug.markLastTurn()
    void adaptiveDebug.copyReport(20).then((ok) => {
      if (ok) {
        setCopied(true)
        window.setTimeout(() => setCopied(false), 1800)
      }
    })
  }

  return (
    <div
      onClick={(event) => event.stopPropagation()}
      onPointerDown={(event) => event.stopPropagation()}
      style={{
        position: 'fixed',
        left: 12,
        bottom: 12,
        zIndex: 600,
        display: 'flex',
        flexDirection: 'column',
        gap: 4,
        maxWidth: 360,
        padding: '6px 8px',
        borderRadius: 'var(--radius-surface)',
        background: 'rgba(12, 12, 16, 0.94)',
        border: hasAlert ? '1px solid rgba(255, 130, 80, 0.8)' : '1px solid rgba(255, 255, 255, 0.18)',
        color: '#f2f2f5',
        fontFamily: 'ui-monospace, SFMono-Regular, Menlo, monospace',
        fontSize: 'var(--type-badge)',
        lineHeight: 1.35,
      }}
    >
      <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 8 }}>
        <span>
          <Plural value={state.turns.length} one="Scroll debug · # turn" other="Scroll debug · # turns" />
          {state.debouncedCount > 0 && (
            <>
              {' · '}
              <Plural value={state.debouncedCount} one="# debounced" other="# debounced" />
            </>
          )}
          {state.flaggedCount > 0 && (
            <>
              {' · '}
              <Plural value={state.flaggedCount} one="# flagged" other="# flagged" />
            </>
          )}
        </span>
        <button
          type="button"
          onClick={() => adaptiveDebug.setEnabled(false)}
          style={btnStyle}
          title={t`Hide debug overlay`}
          aria-label={t`Hide debug overlay`}
        >
          ×
        </button>
      </div>
      {last && (
        <div style={{ color: last.settled?.skippedHasContent ? '#ff9966' : '#c6c6d0', wordBreak: 'break-word' }}>
          #{last.id} {arrow} {delta >= 0 ? `+${delta}` : delta}px [{outcome}]
          {last.settled ? ` -> err ${last.settled.overshootPx}px (${last.settled.ms}ms)` : ' ...'}
          {flags.length > 0 ? ` · ${flags.join(', ')}` : ''}
        </div>
      )}
      <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
        <button
          type="button"
          onClick={(event) => {
            event.currentTarget.blur()
            handleMarkAndCopy()
          }}
          style={primaryBtnStyle}
          title={t`Shortcut: Alt+Shift+D`}
        >
          {copied ? <Trans>Copied log</Trans> : <Trans>Flag skip and copy</Trans>}
        </button>
        <button
          type="button"
          onClick={(event) => {
            event.currentTarget.blur()
            adaptiveDebug.downloadReport()
          }}
          style={btnStyle}
        >
          <Trans>Download JSON</Trans>
        </button>
        <button
          type="button"
          onClick={(event) => {
            event.currentTarget.blur()
            adaptiveDebug.clear()
          }}
          style={btnStyle}
        >
          <Trans>Clear</Trans>
        </button>
      </div>
    </div>
  )
}

const btnStyle: React.CSSProperties = {
  background: 'rgba(255, 255, 255, 0.1)',
  color: '#f2f2f5',
  border: '1px solid rgba(255, 255, 255, 0.18)',
  borderRadius: 'var(--radius-control)',
  padding: '2px 6px',
  fontSize: 'var(--type-badge)',
  cursor: 'pointer',
}

const primaryBtnStyle: React.CSSProperties = {
  ...btnStyle,
  background: 'rgba(235, 110, 52, 0.35)',
  border: '1px solid rgba(255, 130, 80, 0.65)',
}
