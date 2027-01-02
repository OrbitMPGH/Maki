export interface FailureGroup {
  message: string
  files: { id: number; relativePath: string }[]
}

/** What a bulk action left out, by reason, the one that held back most files first. */
export function byReason(failures: readonly { id: number; relativePath: string; message: string }[]): FailureGroup[] {
  const groups = new Map<string, FailureGroup>()
  for (const { id, relativePath, message } of failures) {
    const group = groups.get(message) ?? { message, files: [] }
    group.files.push({ id, relativePath })
    groups.set(message, group)
  }
  return [...groups.values()].sort((a, b) => b.files.length - a.files.length)
}
