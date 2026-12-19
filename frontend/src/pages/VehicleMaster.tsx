import { useEffect, useState, type FormEvent } from 'react'
import { authApiBaseUrl } from '../auth/api'
import './VehicleMaster.css'

type Vehicle = { id: string; vehicleCode: string; vehicleName: string; make: string | null; model: string | null; type: string | null; year: number | null; passengerCapacity: number; luggageCapacity: number; ratePerMile: number | null; description: string | null; registrationNumber: string | null; colour: string | null; vin: string | null; registrationExpiry: string | null; isActive: boolean; revision: string; deactivationReason: string | null; imageKey: string | null }
type Page = { items: Vehicle[]; total: number; page: number; pageSize: number }
type Form = { vehicleName: string; make: string; model: string; type: string; year: string; passengerCapacity: string; luggageCapacity: string; ratePerMile: string; description: string; registrationNumber: string; colour: string; vin: string; registrationExpiry: string }
const empty: Form = { vehicleName: '', make: '', model: '', type: '', year: '', passengerCapacity: '', luggageCapacity: '0', ratePerMile: '', description: '', registrationNumber: '', colour: '', vin: '', registrationExpiry: '' }
const toForm = (v: Vehicle): Form => ({ vehicleName: v.vehicleName, make: v.make ?? '', model: v.model ?? '', type: v.type ?? '', year: v.year?.toString() ?? '', passengerCapacity: String(v.passengerCapacity), luggageCapacity: String(v.luggageCapacity), ratePerMile: v.ratePerMile?.toString() ?? '', description: v.description ?? '', registrationNumber: v.registrationNumber ?? '', colour: v.colour ?? '', vin: v.vin ?? '', registrationExpiry: v.registrationExpiry ?? '' })
async function request(path: string, options: RequestInit = {}) {
  const response = await fetch(`${authApiBaseUrl}/api/admin/vehicles${path}`, { credentials: 'include', cache: 'no-store', ...options })
  if (!response.ok) {
    const body: unknown = await response.json().catch(() => null)
    const message = body && typeof body === 'object' && 'message' in body && typeof body.message === 'string' ? body.message : `Request failed (HTTP ${response.status}).`
    throw new Error(message)
  }
  return response.json()
}
const headers = { 'Content-Type': 'application/json', 'X-Admin-Request': 'vehicle-master' }
export default function VehicleMaster({ onBack }: { onBack: () => void }) {
  const [search, setSearch] = useState('')
  const [active, setActive] = useState('')
  const [page, setPage] = useState(1)
  const [data, setData] = useState<Page | null>(null)
  const [reload, setReload] = useState(0)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const [editing, setEditing] = useState<Vehicle | 'new' | null>(null)
  const [image, setImage] = useState<File | null>(null)
  const [maxYear] = useState(() => new Date().getFullYear() + 1)
  const [form, setForm] = useState<Form>(empty)
  useEffect(() => {
    const controller = new AbortController()
    const params = new URLSearchParams({ page: String(page), pageSize: '25', search })
    if (active) params.set('active', active)
    request(`?${params}`, { signal: controller.signal }).then((result: Page) => { if (!controller.signal.aborted) { setData(result); setError('') } }).catch((e: unknown) => { if (!controller.signal.aborted) setError(e instanceof Error ? e.message : 'Could not load vehicles.') })
    return () => controller.abort()
  }, [page, search, active, reload])
  function edit(vehicle: Vehicle | 'new') { setEditing(vehicle); setForm(vehicle === 'new' ? empty : toForm(vehicle)); setImage(null); setError('') }
  async function uploadImage() {
    if (!editing || editing === 'new' || !image || busy) return
    setBusy(true); setError('')
    const body = new FormData()
    body.append('image', image); body.append('revision', editing.revision)
    try {
      const updated: Vehicle = await request(`/${editing.id}/image`, { method: 'POST', headers: { 'X-Admin-Request': 'vehicle-master' }, body })
      setEditing(updated); setImage(null); setReload((n) => n + 1)
    } catch (e: unknown) { setError(e instanceof Error ? e.message : 'Could not upload image.') } finally { setBusy(false) }
  }
  async function save(event: FormEvent) {
    event.preventDefault()
    if (!editing || busy) return
    setBusy(true); setError('')
    try {
      await request(editing === 'new' ? '' : `/${editing.id}`, { method: editing === 'new' ? 'POST' : 'PUT', headers, body: JSON.stringify({ ...form, year: form.year ? Number(form.year) : null, passengerCapacity: Number(form.passengerCapacity), luggageCapacity: Number(form.luggageCapacity), ratePerMile: Number(form.ratePerMile), registrationExpiry: form.registrationExpiry || null, revision: editing === 'new' ? '00000000-0000-0000-0000-000000000000' : editing.revision }) })
      setEditing(null); setReload((n) => n + 1)
    } catch (e: unknown) { setError(e instanceof Error ? e.message : 'Could not save vehicle.') } finally { setBusy(false) }
  }
  async function changeStatus(vehicle: Vehicle) {
    if (busy) return
    setBusy(true); setError('')
    try {
      const details: { vehicle: Vehicle; existingBookings: number } = await request(`/${vehicle.id}`)
      const current = details.vehicle
      if (!window.confirm(`${current.isActive ? 'Deactivate' : 'Reactivate'} ${current.vehicleName}?${current.isActive ? ` ${details.existingBookings} confirmed or active bookings will remain unchanged.` : ''}`)) return
      let reason: string | null = null
      if (current.isActive) { reason = window.prompt('Optional deactivation reason:', ''); if (reason === null) return }
      await request(`/${current.id}/status`, { method: 'PATCH', headers, body: JSON.stringify({ isActive: !current.isActive, revision: current.revision, reason }) })
      setReload((n) => n + 1)
    } catch (e: unknown) { setError(e instanceof Error ? e.message : 'Could not change status.') } finally { setBusy(false) }
  }
  const field = (key: keyof Form, label: string, required = false, type = 'text', extra: { min?: string; max?: string; step?: string; maxLength?: number } = {}) => <label>{label}<input type={type} required={required} value={form[key]} onChange={(e) => setForm({ ...form, [key]: e.target.value })} {...extra} /></label>
  return <section className="vehicle-master admin-panel"><button type="button" onClick={onBack}>Back to dashboard</button><h1>Vehicle Master</h1>{error && <p role="alert" className="admin-count-error">{error}</p>}
    {editing ? <form onSubmit={(e) => void save(e)} className="vehicle-form"><h2>{editing === 'new' ? 'Add vehicle' : `Edit ${editing.vehicleName}`}</h2>
      {field('vehicleName', 'Vehicle name', true, 'text', { maxLength: 100 })}{field('make', 'Make', true, 'text', { maxLength: 100 })}{field('model', 'Model', true, 'text', { maxLength: 100 })}{field('type', 'Vehicle type', true, 'text', { maxLength: 100 })}{field('year', 'Year', false, 'number', { min: '1886', max: String(maxYear), step: '1' })}{field('passengerCapacity', 'Passenger capacity', true, 'number', { min: '1', step: '1' })}{field('luggageCapacity', 'Luggage capacity', true, 'number', { min: '0', step: '1' })}{field('ratePerMile', 'Rate per mile ($)', true, 'number', { min: '0.01', step: '0.01' })}{field('registrationNumber', 'Registration number', false, 'text', { maxLength: 50 })}{field('colour', 'Colour', false, 'text', { maxLength: 50 })}{field('vin', 'VIN', false, 'text', { maxLength: 50 })}{field('registrationExpiry', 'Registration expiry', false, 'date')}{field('description', 'Description', false, 'text', { maxLength: 500 })}<div><button disabled={busy} type="submit">Save</button> <button disabled={busy} type="button" onClick={() => setEditing(null)}>Cancel</button></div>{editing === 'new' ? <p>Save the vehicle first, then edit it to upload an image.</p> : <div>{editing.imageKey && <img src={`${authApiBaseUrl}/api/admin/vehicles/${encodeURIComponent(editing.id)}/image?revision=${encodeURIComponent(editing.revision)}`} alt={editing.vehicleName} style={{ maxWidth: '100%', maxHeight: '200px' }} />}<label>Vehicle image (JPEG or PNG, up to 5 MB and 4096 × 4096 pixels)<input type="file" accept="image/jpeg,image/png" onChange={(e) => setImage(e.target.files?.[0] ?? null)} /></label><button type="button" disabled={!image || busy} onClick={() => void uploadImage()}>Upload image</button></div>}</form> : <>
      <div className="vehicle-filters"><label>Search name or ID <input value={search} onChange={(e) => { setSearch(e.target.value); setPage(1) }} /></label><label>Status <select value={active} onChange={(e) => { setActive(e.target.value); setPage(1) }}><option value="">All</option><option value="true">Active</option><option value="false">Inactive</option></select></label><button type="button" onClick={() => edit('new')}>Add vehicle</button></div>
      {!data && !error && <p role="status">Loading vehicles...</p>}<div className="admin-table-wrap"><table className="admin-table"><thead><tr><th>Vehicle</th><th>ID</th><th>Rate / mile</th><th>Status</th><th>Actions</th></tr></thead><tbody>{data?.items.map((v) => <tr key={v.id}><td>{v.vehicleName}</td><td>{v.vehicleCode}<br />{v.id}</td><td>{v.ratePerMile === null ? 'Not set' : `$${v.ratePerMile.toFixed(2)}`}</td><td>{v.isActive ? 'Active' : 'Inactive'}</td><td><button type="button" onClick={() => edit(v)}>View / edit</button> <button type="button" disabled={busy} onClick={() => void changeStatus(v)}>{v.isActive ? 'Deactivate' : 'Reactivate'}</button></td></tr>)}</tbody></table></div>{data && <div><p>{data.total} vehicles</p><button disabled={page === 1} type="button" onClick={() => setPage(page - 1)}>Previous</button> Page {page} <button disabled={page * data.pageSize >= data.total} type="button" onClick={() => setPage(page + 1)}>Next</button></div>}</>}
  </section>
}
