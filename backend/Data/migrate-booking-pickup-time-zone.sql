ALTER TABLE "Bookings"
	ADD COLUMN IF NOT EXISTS "PickupTimeZoneId" character varying(100);
