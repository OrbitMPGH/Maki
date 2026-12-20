const PROBE = 'data:image/jxl;base64,/woAEBAJCAABADQASxiLFcJJwuUB9oIMBA=='
let known: boolean | null = null
let pending: Promise<boolean> | null = null

async function decodes(): Promise<boolean> {
  if (typeof Image === 'undefined') return false
  try { const image = new Image(); image.src = PROBE; await image.decode(); return image.naturalWidth === 1 } catch { return false }
}

export function jpegXlSupported(): Promise<boolean> { pending ??= decodes().then((supported) => (known = supported)); return pending }

export async function jpegXlAccept(): Promise<Record<string, string>> { return (await jpegXlSupported()) ? { Accept: 'image/jxl,image/avif,image/webp,image/*;q=0.9,*/*;q=0.8' } : {} }

export function jpegXlSupportedNow(): boolean | null { return known }
