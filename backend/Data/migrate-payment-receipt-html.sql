-- Apply before deploying the HTML receipt feature. Existing receipts remain unchanged.
BEGIN;
ALTER TABLE "PaymentReceipts" ADD COLUMN IF NOT EXISTS "HtmlContent" text;
COMMIT;
