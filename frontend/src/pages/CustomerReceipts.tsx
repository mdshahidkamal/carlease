import { useEffect, useState } from 'react'
import { authApiBaseUrl } from '../auth/api'

interface ReceiptSummary { bookingReference: string; issuedAtUtc: string; hasHtmlReceipt?: boolean }

export default function CustomerReceipts() {
  const [receipts, setReceipts] = useState<ReceiptSummary[] | null>(null)
  const [error, setError] = useState('')

  useEffect(() => {
    const controller = new AbortController()
    void fetch(`${authApiBaseUrl}/api/bookings/receipts`, { credentials: 'include', cache: 'no-store', signal: controller.signal })
      .then(async (response) => {
        if (!response.ok) throw new Error('Could not load your receipts. Please sign in again or refresh the page.')
        const data: ReceiptSummary[] = await response.json()
        if (!controller.signal.aborted) setReceipts(data)
      })
      .catch((reason: unknown) => { if (!controller.signal.aborted) setError(reason instanceof Error ? reason.message : 'Could not load receipts.') })
    return () => controller.abort()
  }, [])

  return <section className="customer-rides" aria-labelledby="receipt-history-title">
    <h2 id="receipt-history-title">Payment receipts</h2>
    {error && <p role="alert">{error}</p>}
    {!receipts && !error && <p role="status">Loading receipts...</p>}
    {receipts?.length === 0 && <p>No payment receipts yet.</p>}
    {receipts && receipts.length > 0 && <div className="customer-rides-scroll"><table><thead><tr><th>Booking ID</th><th>Issued</th><th>Receipt</th></tr></thead><tbody>
      {receipts.map((receipt) => <tr key={receipt.bookingReference}><td>{receipt.bookingReference}</td><td>{new Date(receipt.issuedAtUtc).toLocaleDateString()}</td><td>{receipt.hasHtmlReceipt ? <><a href={`${authApiBaseUrl}/api/bookings/${encodeURIComponent(receipt.bookingReference)}/receipt/html`} target="_blank" rel="noopener noreferrer">View HTML</a> · <a href={`${authApiBaseUrl}/api/bookings/${encodeURIComponent(receipt.bookingReference)}/receipt/html?download=true`}>Download HTML</a></> : 'HTML receipt unavailable; please contact Royal Limo Service.'}</td></tr>)}
    </tbody></table></div>}
  </section>
}
