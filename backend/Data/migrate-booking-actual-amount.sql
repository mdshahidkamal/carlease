-- Apply after migrate-booking-payment-method.sql and migrate-payment-receipts.sql, before deploying the API.
BEGIN;
ALTER TABLE public."Bookings" ADD COLUMN IF NOT EXISTS "ActualAmount_Dollars" numeric(12,2);
DO $$
BEGIN
	IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'CK_Bookings_ActualAmount_Dollars' AND conrelid = 'public."Bookings"'::regclass) THEN
		ALTER TABLE public."Bookings" ADD CONSTRAINT "CK_Bookings_ActualAmount_Dollars" CHECK ("ActualAmount_Dollars" IS NULL OR "ActualAmount_Dollars" > 0);
	END IF;
END $$;
UPDATE public."Bookings" AS booking
SET "ActualAmount_Dollars" = receipt."PaidAmountDollars", "PaymentMethod" = receipt."PaymentMethod"
FROM public."PaymentReceipts" AS receipt
WHERE receipt."BookingId" = booking."Id" AND booking."Status" = 'COMPLETED' AND booking."ActualAmount_Dollars" IS NULL;
COMMIT;
