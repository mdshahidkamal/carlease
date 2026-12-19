import { useEffect, useRef, useState } from 'react'
import { authApiBaseUrl } from '../auth/api'

interface ReceiptSummary { bookingReference: string; issuedAtUtc: string }
interface PreparedReceipt { reference: string; url: string; file: File }

async function toPng(svg: Blob): Promise<Blob> {
  const url = URL.createObjectURL(svg)
  try {
    const image = new Image()
    image.src = url
    await image.decode()
    const canvas = document.createElement('canvas')
    canvas.width = image.naturalWidth
    canvas.height = image.naturalHeight
    const context = canvas.getContext('2d')
    if (!context) throw new Error('Your browser cannot create a receipt image.')
    context.drawImage(image, 0, 0)
    return await new Promise((resolve, reject) => canvas.toBlob((blob) => blob ? resolve(blob) : reject(new Error('Could not create the receipt image.')), 'image/png'))
  } finally {
    URL.revokeObjectURL(url)
  }
}

export default function CustomerReceipts() {
  const [receipts, setReceipts] = useState<ReceiptSummary[] | null>(null)
  const [error, setError] = useState('')
  const [loading, setLoading] = useState(false)
  const [prepared, setPrepared] = useState<PreparedReceipt | null>(null)
  const preparedUrl = useRef<string | null>(null)

  useEffect(() => {
    const controller = new AbortController()
    void fetch(`${authApiBaseUrl}/api/bookings/receipts`, { credentials: 'include', cache: 'no-store', signal: controller.signal })
      .then(async (response) => {
        if (!response.ok) throw new Error('Could not load your receipts. Please sign in again or refresh the page.')
        const data: ReceiptSummary[] = await response.json()
        if (!controller.signal.aborted) setReceipts(data)
      })
      .catch((reason: unknown) => { if (!controller.signal.aborted) setError(reason instanceof Error ? reason.message : 'Could not load receipts.') })
    return () => { controller.abort(); if (preparedUrl.current) URL.revokeObjectURL(preparedUrl.current) }
  }, [])

  async function prepare(reference: string) {
    setLoading(true)
    setError('')
    try {
      const response = await fetch(`${authApiBaseUrl}/api/bookings/${encodeURIComponent(reference)}/receipt`, { credentials: 'include', cache: 'no-store' })
      if (!response.ok) throw new Error(`Could not load the receipt (HTTP ${response.status}).`)
      const png = await toPng(await response.blob())
      const file = new File([png], `receipt-${reference}.png`, { type: 'image/png' })
      const url = URL.createObjectURL(file)
      if (preparedUrl.current) URL.revokeObjectURL(preparedUrl.current)
      preparedUrl.current = url
      setPrepared({ reference, url, file })
    } catch (reason: unknown) {
      setError(reason instanceof Error ? reason.message : 'Could not prepare the receipt.')
    } finally { setLoading(false) }
  }

  async function share(receipt: PreparedReceipt) {
    try { await navigator.share({ files: [receipt.file], title: `Receipt ${receipt.reference}` }) }
    catch (reason: unknown) { if (!(reason instanceof DOMException && reason.name === 'AbortError')) setError('Could not share the receipt. Try downloading it instead.') }
  }

  return <section className="customer-rides" aria-labelledby="receipt-history-title">
    <h2 id="receipt-history-title">Payment receipts</h2>
    {error && <p role="alert">{error}</p>}
    {!receipts && !error && <p role="status">Loading receipts...</p>}
    {receipts?.length === 0 && <p>No payment receipts yet.</p>}
    {receipts && receipts.length > 0 && <div className="customer-rides-scroll"><table><thead><tr><th>Booking ID</th><th>Issued</th><th>Receipt</th></tr></thead><tbody>
      {receipts.map((receipt) => <tr key={receipt.bookingReference}><td>{receipt.bookingReference}</td><td>{new Date(receipt.issuedAtUtc).toLocaleDateString()}</td><td><button type="button" disabled={loading} onClick={() => void prepare(receipt.bookingReference)}>View receipt</button></td></tr>)}
    </tbody></table></div>}
    {prepared && <div><p>Receipt for {prepared.reference}</p><img src={prepared.url} alt={`Payment receipt for ${prepared.reference}`} style={{ maxWidth: '100%', height: 'auto' }} /><p><a href={prepared.url} download={prepared.file.name}>Download PNG</a>{typeof navigator.canShare === 'function' && navigator.canShare({ files: [prepared.file] }) && <> · <button type="button" onClick={() => void share(prepared)}>Share or save image</button></>}</p><p>On mobile, use Share or long-press the image to save it to your photo library.</p></div>}
  </section>
}
