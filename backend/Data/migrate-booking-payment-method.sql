-- Apply before deploying the payment-method booking API. Existing bookings remain unspecified.
BEGIN;
ALTER TABLE public."Bookings" ADD COLUMN IF NOT EXISTS "PaymentMethod" varchar(20);
DO $$
BEGIN
	IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'CK_Bookings_PaymentMethod' AND conrelid = 'public."Bookings"'::regclass) THEN
		ALTER TABLE public."Bookings" ADD CONSTRAINT "CK_Bookings_PaymentMethod"
			CHECK ("PaymentMethod" IS NULL OR "PaymentMethod" IN ('CASH', 'ZELLE', 'CREDIT_CARD'));
	END IF;
END $$;
COMMIT;
