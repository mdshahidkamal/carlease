export function customerBookingStatus(status: string) {
  return status === 'USER_CANCELLED' ? 'Cancelled by you' : status.replaceAll('_', ' ')
}
