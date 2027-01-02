declare module 'virtual:maki-stories' {
  export const files: Record<string, () => Promise<{ default: Record<string, unknown>; order: string[] }>>
}
