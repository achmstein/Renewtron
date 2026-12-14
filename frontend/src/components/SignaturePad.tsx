import { useCallback, useEffect, useRef, useState } from 'react'

type Props = {
  /** The signature as a transparent PNG data: URL after each stroke; null when the box is empty. */
  onChange: (dataUrl: string | null) => void
  disabled?: boolean
}

/** Ink shorter than this (in CSS pixels) is a tap or a slip, not a signature. */
const MIN_INK = 40

/**
 * A box to sign in with a finger, pen or mouse. Draws at the screen's pixel density so the
 * signature stays sharp when staff put it on ASIC's pages.
 */
export default function SignaturePad({ onChange, disabled }: Props) {
  const canvasRef = useRef<HTMLCanvasElement>(null)
  const drawing = useRef(false)
  const last = useRef<{ x: number; y: number } | null>(null)
  const ink = useRef(0)
  const [empty, setEmpty] = useState(true)

  // Size the drawing surface to the box (and keep it on resize; a resize clears it).
  const fit = useCallback(() => {
    const canvas = canvasRef.current
    if (!canvas) return
    const ratio = Math.min(window.devicePixelRatio || 1, 3)
    const { width, height } = canvas.getBoundingClientRect()
    canvas.width = Math.round(width * ratio)
    canvas.height = Math.round(height * ratio)
    const ctx = canvas.getContext('2d')!
    ctx.setTransform(ratio, 0, 0, ratio, 0, 0)
    ctx.lineCap = 'round'
    ctx.lineJoin = 'round'
    ctx.lineWidth = 2.5
    ctx.strokeStyle = '#111827'
    ink.current = 0
    setEmpty(true)
    onChange(null)
  }, [onChange])

  useEffect(() => {
    fit()
    let lastWidth = canvasRef.current?.getBoundingClientRect().width ?? 0
    const onResize = () => {
      // Phones fire resize when the address bar slides; only a real width change clears it.
      const width = canvasRef.current?.getBoundingClientRect().width ?? 0
      if (Math.abs(width - lastWidth) > 1) { lastWidth = width; fit() }
    }
    window.addEventListener('resize', onResize)
    return () => window.removeEventListener('resize', onResize)
  }, [fit])

  const point = (e: React.PointerEvent<HTMLCanvasElement>) => {
    const rect = e.currentTarget.getBoundingClientRect()
    return { x: e.clientX - rect.left, y: e.clientY - rect.top }
  }

  const down = (e: React.PointerEvent<HTMLCanvasElement>) => {
    if (disabled) return
    e.preventDefault()
    e.currentTarget.setPointerCapture(e.pointerId)
    drawing.current = true
    const p = point(e)
    last.current = p
    const ctx = e.currentTarget.getContext('2d')!
    ctx.beginPath()
    ctx.arc(p.x, p.y, ctx.lineWidth / 2, 0, Math.PI * 2)
    ctx.fillStyle = ctx.strokeStyle
    ctx.fill()
  }

  const move = (e: React.PointerEvent<HTMLCanvasElement>) => {
    if (!drawing.current || !last.current) return
    e.preventDefault()
    const ctx = e.currentTarget.getContext('2d')!
    const p = point(e)
    ctx.beginPath()
    ctx.moveTo(last.current.x, last.current.y)
    ctx.lineTo(p.x, p.y)
    ctx.stroke()
    ink.current += Math.hypot(p.x - last.current.x, p.y - last.current.y)
    last.current = p
  }

  const up = (e: React.PointerEvent<HTMLCanvasElement>) => {
    if (!drawing.current) return
    drawing.current = false
    last.current = null
    if (e.currentTarget.hasPointerCapture(e.pointerId)) e.currentTarget.releasePointerCapture(e.pointerId)
    const signed = ink.current >= MIN_INK
    setEmpty(!signed)
    onChange(signed ? e.currentTarget.toDataURL('image/png') : null)
  }

  const clear = () => {
    const canvas = canvasRef.current
    if (!canvas) return
    canvas.getContext('2d')!.clearRect(0, 0, canvas.width, canvas.height)
    ink.current = 0
    setEmpty(true)
    onChange(null)
  }

  return (
    <div>
      <div className="relative rounded-lg border-2 border-dashed border-gray-300 bg-white focus-within:border-brand">
        <canvas
          ref={canvasRef}
          aria-label="Sign here"
          role="img"
          className="block h-44 w-full cursor-crosshair touch-none select-none rounded-lg"
          onPointerDown={down}
          onPointerMove={move}
          onPointerUp={up}
          onPointerCancel={up}
        />
        {empty ? (
          <span className="pointer-events-none absolute inset-0 flex items-center justify-center text-sm text-gray-400">
            Sign here with your finger or mouse
          </span>
        ) : null}
        <span className="pointer-events-none absolute bottom-6 left-6 right-6 border-b border-gray-300" aria-hidden />
      </div>
      <div className="mt-2 flex justify-end">
        <button type="button" onClick={clear} disabled={disabled || empty} className="text-sm font-medium text-gray-600 hover:text-gray-900 disabled:opacity-40">
          Clear
        </button>
      </div>
    </div>
  )
}
