export const paymentMethods = [
  { value: 'CASH', label: 'Cash' },
  { value: 'ZELLE', label: 'Zelle' },
  { value: 'CREDIT_CARD', label: 'Credit Card' },
] as const

export type PaymentMethod = typeof paymentMethods[number]['value']

export function isPaymentMethod(value: unknown): value is PaymentMethod {
  return paymentMethods.some((method) => method.value === value)
}

export function paymentMethodLabel(value: PaymentMethod | null): string {
  if (value === null) return 'Not specified'
  const method = paymentMethods.find((option) => option.value === value)
  if (!method) throw new Error('Invalid payment method.')
  return method.label
}
