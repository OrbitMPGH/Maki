export async function copyText(text: string): Promise<boolean> {
  if (typeof navigator.clipboard?.writeText === 'function') {
    try { await navigator.clipboard.writeText(text); return true } catch {
    }
  }
  const previous = document.activeElement as HTMLElement | null
  const host = previous?.closest('[role="dialog"]') ?? document.body
  const area = document.createElement('textarea')
  area.value = text
  area.readOnly = true
  area.style.position = 'fixed'
  area.style.opacity = '0'
  host.appendChild(area)
  area.focus()
  area.select()
  try { return document.execCommand('copy') } catch { return false } finally { host.removeChild(area); previous?.focus?.() }
}
