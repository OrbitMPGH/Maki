import type { ChangeEvent } from 'react'

export const onVal = (set: (v: string) => void) => (e: ChangeEvent<HTMLInputElement | HTMLTextAreaElement>) => set(e.currentTarget.value)
export const onChk = (set: (v: boolean) => void) => (e: ChangeEvent<HTMLInputElement>) => set(e.currentTarget.checked)
