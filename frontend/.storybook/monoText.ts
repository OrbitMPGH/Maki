export const monoText =
  (value: string | RegExp) =>
  (_: string, el: Element | null): boolean => {
    if (!el?.classList.contains('mono-value-text')) return false
    const text = el.textContent ?? ''
    return typeof value === 'string' ? text === value : value.test(text)
  }
