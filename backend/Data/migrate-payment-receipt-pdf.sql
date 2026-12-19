-- Apply before deploying the PDF receipt API. Existing image receipts remain available.
BEGIN;
ALTER TABLE public."PaymentReceipts" ADD COLUMN IF NOT EXISTS "PdfContent" bytea;
COMMIT;
