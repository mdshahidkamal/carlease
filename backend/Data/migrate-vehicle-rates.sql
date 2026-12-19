-- Apply before deploying the per-mile pricing API. Review active vehicles after migration.
BEGIN;
ALTER TABLE public."Vehicles" ADD COLUMN IF NOT EXISTS "RatePerMile" numeric(12,2);
DO $$
BEGIN
	IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'CK_Vehicles_RatePerMile' AND conrelid = 'public."Vehicles"'::regclass) THEN
		ALTER TABLE public."Vehicles" ADD CONSTRAINT "CK_Vehicles_RatePerMile" CHECK ("RatePerMile" > 0);
	END IF;
END $$;
UPDATE public."Vehicles"
SET "RatePerMile" = CASE
	WHEN "VehicleCode" IN ('LEXUS_RX350', 'MITSUBISHI_OUTLANDER') THEN 2.00
	WHEN "VehicleCode" = 'CHEVROLET_OUTLANDER' THEN 3.00
END
WHERE "VehicleCode" IN ('LEXUS_RX350', 'MITSUBISHI_OUTLANDER', 'CHEVROLET_OUTLANDER')
  AND "RatePerMile" IS NULL;
COMMIT;
