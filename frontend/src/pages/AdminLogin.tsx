import { useEffect, useRef, useState } from 'react'
import { authApiBaseUrl } from '../auth/api'
import AdminPage from './AdminPage'
import './AdminLogin.css'

type AdminSession = { canChangeStatus: boolean; mustChangePassword: boolean }

function isAdminSession(value: unknown): value is AdminSession {
  return !!value && typeof value === 'object' && 'canChangeStatus' in value && typeof value.canChangeStatus === 'boolean' &&
    'mustChangePassword' in value && typeof value.mustChangePassword === 'boolean'
}

export default function AdminLogin() {
  const [session, setSession] = useState<AdminSession | null>(null)
  const [checking, setChecking] = useState(true)
  const [attempt, setAttempt] = useState(0)
  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [newPassword, setNewPassword] = useState('')
  const [confirmPassword, setConfirmPassword] = useState('')
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const [submitting, setSubmitting] = useState(false)
  const dialog = useRef<HTMLDialogElement>(null)

  useEffect(() => {
    if (!checking && (!session || session.mustChangePassword) && !dialog.current?.open) dialog.current?.showModal()
  }, [checking, session])

  useEffect(() => {
    const controller = new AbortController()
    void fetch(`${authApiBaseUrl}/api/admin/session`, { credentials: 'include', cache: 'no-store', signal: controller.signal })
      .then(async (response) => {
        if (response.status === 401) return null
        if (!response.ok) throw new Error(`Could not check admin sign-in (HTTP ${response.status}).`)
        const data: unknown = await response.json()
        if (!isAdminSession(data)) throw new Error('The server returned an invalid admin session.')
        return data
      })
      .then((data) => { if (!controller.signal.aborted) { setSession(data); setChecking(false) } })
      .catch((reason: unknown) => { if (!controller.signal.aborted) { setError(reason instanceof Error ? reason.message : 'Could not check admin sign-in.'); setChecking(false) } })
    return () => controller.abort()
  }, [attempt])

  async function login(event: React.FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (submitting) return
    setSubmitting(true)
    setError('')
    setMessage('')
    try {
      const response = await fetch(`${authApiBaseUrl}/api/admin/session`, {
        method: 'POST', credentials: 'include', headers: { 'Content-Type': 'application/json', 'X-Admin-Request': 'login' },
        body: JSON.stringify({ username, password }),
      })
      if (response.status === 401) throw new Error('Invalid username or password.')
      if (response.status === 429) throw new Error('Too many sign-in attempts. Please wait ten minutes and try again.')
      if (!response.ok) throw new Error(`Admin sign-in is unavailable (HTTP ${response.status}).`)
      const data: unknown = await response.json()
      if (!isAdminSession(data)) throw new Error('The server returned an invalid admin session.')
      setPassword('')
      setSession(data)
    } catch (reason: unknown) {
      setError(reason instanceof Error ? reason.message : 'Could not sign in.')
    } finally {
      setSubmitting(false)
    }
  }

  async function changePassword(event: React.FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (submitting) return
    if (newPassword !== confirmPassword) { setError('The new passwords do not match.'); return }
    setSubmitting(true)
    setError('')
    try {
      const response = await fetch(`${authApiBaseUrl}/api/admin/session/password`, {
        method: 'POST', credentials: 'include', headers: { 'Content-Type': 'application/json', 'X-Admin-Request': 'password' },
        body: JSON.stringify({ currentPassword: password, newPassword }),
      })
      if (response.status === 401) throw new Error('Your session expired. Reload the page and sign in again.')
      if (response.status === 400) throw new Error('Check the current password and choose a different password of at least 12 characters.')
      if (response.status === 429) throw new Error('Too many attempts. Please wait ten minutes and try again.')
      if (!response.ok) throw new Error(`Could not change the password (HTTP ${response.status}).`)
      setSession(null)
      setPassword('')
      setNewPassword('')
      setConfirmPassword('')
      setMessage('Password changed. Sign in with your new password.')
    } catch (reason: unknown) {
      setError(reason instanceof Error ? reason.message : 'Could not change the password.')
    } finally {
      setSubmitting(false)
    }
  }

  async function logout() {
    try {
      const response = await fetch(`${authApiBaseUrl}/api/admin/session`, { method: 'DELETE', credentials: 'include', headers: { 'X-Admin-Request': 'logout' } })
      if (!response.ok) throw new Error(`Could not sign out (HTTP ${response.status}).`)
      setSession(null)
      setUsername('')
      setPassword('')
      setNewPassword('')
      setConfirmPassword('')
      setError('')
      setMessage('')
    } catch (reason: unknown) {
      setError(reason instanceof Error ? reason.message : 'Could not sign out.')
    }
  }

  if (checking) return <main className="admin-login"><p role="status">Checking admin sign-in...</p></main>
  if (session && !session.mustChangePassword) return <><div className="admin-login-bar">{error && <span role="alert">{error} </span>}<button type="button" onClick={() => void logout()}>Sign out</button></div><AdminPage canChangeStatus={session.canChangeStatus} /></>
  const changing = session?.mustChangePassword === true
  return <main className="admin-login"><dialog ref={dialog} className="admin-login-dialog" aria-labelledby="admin-login-title" onCancel={(event) => event.preventDefault()}><form onSubmit={(event) => void (changing ? changePassword(event) : login(event))} className="admin-login-form">
    <h1 id="admin-login-title">{changing ? 'Change temporary password' : 'Admin sign in'}</h1>
    {!changing && <label>Username<input autoComplete="username" maxLength={128} required value={username} onChange={(event) => setUsername(event.target.value)} /></label>}
    <label>{changing ? 'Temporary password' : 'Password'}<input type="password" autoComplete="current-password" maxLength={128} required value={password} onChange={(event) => setPassword(event.target.value)} /></label>
    {changing && <><label>New password<input type="password" autoComplete="new-password" minLength={12} maxLength={128} required value={newPassword} onChange={(event) => setNewPassword(event.target.value)} /></label><label>Confirm new password<input type="password" autoComplete="new-password" minLength={12} maxLength={128} required value={confirmPassword} onChange={(event) => setConfirmPassword(event.target.value)} /></label></>}
    {message && <p role="status">{message}</p>}
    {error && <p role="alert">{error} {!changing && <button type="button" onClick={() => { setError(''); setChecking(true); setAttempt((value) => value + 1) }}>Retry connection</button>}</p>}
    <button type="submit" disabled={submitting}>{submitting ? 'Please wait...' : changing ? 'Change password' : 'Sign in'}</button>
    {changing && <button type="button" disabled={submitting} onClick={() => void logout()}>Sign out</button>}
  </form></dialog></main>
}
