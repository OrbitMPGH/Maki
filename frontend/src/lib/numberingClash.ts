export interface NumberingClashPair { sub: string; whole: string }

export function parseNumberingClash(value: string | null | undefined): NumberingClashPair[] {
  if (!value) return []
  return value .split(';') .map((pair) => pair.split('|')) .filter((parts): parts is [string, string] => parts.length === 2 && !!parts[0] && !!parts[1])
    .map(([sub, whole]) => ({ sub, whole }))
}
