import { useEffect, useState } from 'react'

/** Shows `first`, a picture that is on screen already, until `cover` can be drawn without a gap. */
export function useSharperCover(first: string | null, cover: string | null): string | null {
  const [ready, setReady] = useState<string | null>(null)
  const swapping = Boolean(first && cover && first !== cover)
  useEffect(() => {
    if (!swapping || !cover) return
    let gone = false
    const img = new Image()
    img.src = cover
    // One that can't be decoded goes in anyway, for the browser to show what it shows today.
    const done = () => {
      if (!gone) setReady(cover)
    }
    img.decode().then(done, done)
    return () => {
      gone = true
    }
  }, [swapping, cover])
  return swapping && ready !== cover ? first : cover
}
