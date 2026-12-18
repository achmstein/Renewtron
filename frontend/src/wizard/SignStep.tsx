import { useEffect, useRef, useState } from 'react'
import { api } from '../api/client'
import GridBackground from '../components/GridBackground'
import SignaturePad from '../components/SignaturePad'
import { FunnelStep, trackStep } from '../lib/tracking'

type Props = {
  /** The names paid for, when the page knows them (Renewtron's checkout); empty otherwise. */
  names: string[]
  /** Sends the signature; resolves once it's kept (or there's nothing to sign for). */
  send: (signature: string) => Promise<void>
  /** On to the portal. */
  onDone: () => void
  /** From a signing link rather than straight after paying: no "Payment received". */
  fromLink?: boolean
  /** The paid visit, when there is one, so the funnel can join the steps to it. */
  leadId?: string
}

/**
 * "Confirm and sign", straight after paying and before the Business Portal. ASIC won't send an
 * ASIC key to us for a holder who hasn't signed anything, so the customer signs ASIC's
 * declaration here and staff sign ASIC's pages with it.
 */
export default function SignStep({ names, send, onDone, fromLink, leadId }: Props) {
  const [points, setPoints] = useState<string[] | null>(null)
  const [signature, setSignature] = useState<string | null>(null)
  const [sending, setSending] = useState(false)
  const [error, setError] = useState('')
  const [failures, setFailures] = useState(0)

  // Reached the sign page: once per mount (StrictMode mounts twice in development).
  const trackedView = useRef(false)
  useEffect(() => {
    if (trackedView.current) return
    trackedView.current = true
    trackStep(FunnelStep.SignViewed, { leadId })
  }, [leadId])

  const skip = () => {
    trackStep(FunnelStep.SignSkipped, { leadId })
    onDone()
  }

  useEffect(() => {
    let active = true
    const load = (attempt: number) => api.signDeclaration()
      .then((d) => { if (active) setPoints(d.points) })
      .catch(() => {
        if (!active) return
        if (attempt < 3) window.setTimeout(() => void load(attempt + 1), 1500)
        else {
          setPoints([]); setFailures(1); setError('We couldn’t load this page. Please continue to your portal.')
          trackStep(FunnelStep.SignFailed, { leadId, detail: 'The declaration didn’t load' })
        }
      })
    void load(1)
    return () => { active = false }
  // Loads once; leadId only labels the failure it reports.
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  const submit = async (e: React.FormEvent) => {
    e.preventDefault()
    if (!signature) { setError('Please sign in the box above.'); return }
    setError('')
    setSending(true)
    try {
      await send(signature)
      trackStep(FunnelStep.SignSubmitted, { leadId })
      onDone()
    } catch (err) {
      setFailures((n) => n + 1)
      const message = err instanceof Error && err.message ? err.message : 'Your signature didn’t go through. Please try again.'
      setError(message)
      trackStep(FunnelStep.SignFailed, { leadId, detail: message })
    } finally {
      setSending(false)
    }
  }

  return (
    <div className="relative isolate overflow-auto flex-1">
      <GridBackground />
      <div className="mx-auto max-w-xl px-4 py-10 sm:px-6 sm:py-16">
        <form onSubmit={submit} className="rounded-xl bg-white p-6 shadow-lg ring-1 ring-gray-200 sm:p-8">
          {fromLink ? null : (
            <p className="mb-4 inline-flex items-center gap-1.5 rounded-full bg-green-50 px-3 py-1 text-xs font-medium text-green-700 ring-1 ring-inset ring-green-600/20">
              <svg className="h-3.5 w-3.5" fill="none" viewBox="0 0 24 24" strokeWidth="2.5" stroke="currentColor" aria-hidden>
                <path strokeLinecap="round" strokeLinejoin="round" d="M5 13l4 4L19 7" />
              </svg>
              Payment received
            </p>
          )}
          <h1 className="text-2xl font-bold tracking-tight text-gray-900">Confirm and sign</h1>
          {names.length === 1 ? (
            <p className="mt-3 text-sm font-medium text-gray-900">{names[0]}</p>
          ) : names.length > 1 ? (
            <ul className="mt-3 list-disc space-y-0.5 pl-5 text-sm font-medium text-gray-900">
              {names.map((n) => <li key={n}>{n}</li>)}
            </ul>
          ) : null}

          <div className="mt-6 rounded-lg bg-gray-50 p-4 text-sm text-gray-700 ring-1 ring-gray-100">
            <p className="font-medium text-gray-900">By signing below you declare:</p>
            {points === null ? (
              <div className="mt-3 space-y-2" aria-hidden>
                <div className="h-3 w-full animate-pulse rounded bg-gray-200" />
                <div className="h-3 w-11/12 animate-pulse rounded bg-gray-200" />
                <div className="h-3 w-4/5 animate-pulse rounded bg-gray-200" />
              </div>
            ) : (
              <ol className="mt-2 list-decimal space-y-2 pl-5">
                {points.map((p) => <li key={p}>{p}</li>)}
              </ol>
            )}
          </div>

          <div className="mt-6">
            <label className="block text-sm font-medium text-gray-900">Sign here</label>
            <div className="mt-2">
              <SignaturePad onChange={setSignature} disabled={sending} />
            </div>
          </div>

          {error ? <p className="mt-3 text-sm text-red-600" role="alert">{error}</p> : null}

          <button
            type="submit"
            disabled={sending || !points || points.length === 0}
            className="mt-4 flex w-full items-center justify-center gap-2 rounded-md bg-brand px-4 py-3 text-sm font-semibold text-white shadow-sm hover:bg-brand-dark disabled:opacity-60"
          >
            {sending ? (
              <svg className="h-4 w-4 animate-spin" fill="none" viewBox="0 0 24 24" aria-hidden>
                <circle className="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" strokeWidth="4" />
                <path className="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z" />
              </svg>
            ) : null}
            {sending ? 'Saving your signature…' : fromLink ? 'Sign' : 'Sign and continue'}
          </button>

          {/* A paid customer is never stuck here: after a failure they can carry on, and we follow up. */}
          {failures > 0 && !fromLink ? (
            <button type="button" onClick={skip} className="mt-3 block w-full text-center text-sm font-medium text-gray-600 hover:text-gray-900">
              Continue to my portal
            </button>
          ) : null}
        </form>
      </div>
    </div>
  )
}
