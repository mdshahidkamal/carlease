-- Apply after migrate-vehicle-rates.sql and before deploying the vehicle master API.
BEGIN;
ALTER TABLE public."Vehicles"
	ADD COLUMN IF NOT EXISTS "Make" varchar(100),
	ADD COLUMN IF NOT EXISTS "Model" varchar(100),
	ADD COLUMN IF NOT EXISTS "Year" integer,
	ADD COLUMN IF NOT EXISTS "Type" varchar(100),
	ADD COLUMN IF NOT EXISTS "RegistrationNumber" varchar(50),
	ADD COLUMN IF NOT EXISTS "Colour" varchar(50),
	ADD COLUMN IF NOT EXISTS "Vin" varchar(50),
	ADD COLUMN IF NOT EXISTS "RegistrationExpiry" date,
	ADD COLUMN IF NOT EXISTS "ImageKey" varchar(512),
	ADD COLUMN IF NOT EXISTS "CreatedBy" uuid,
	ADD COLUMN IF NOT EXISTS "UpdatedBy" uuid,
	ADD COLUMN IF NOT EXISTS "DeactivationReason" varchar(500),
	ADD COLUMN IF NOT EXISTS "Revision" uuid NOT NULL DEFAULT gen_random_uuid();
CREATE TABLE IF NOT EXISTS public."VehicleAudit" (
	"Id" uuid PRIMARY KEY,
	"VehicleId" uuid NOT NULL REFERENCES public."Vehicles" ("Id") ON DELETE RESTRICT,
	"AdminId" uuid NOT NULL,
	"Action" varchar(32) NOT NULL,
	"BeforeJson" text,
	"AfterJson" text NOT NULL,
	"ChangedAtUtc" timestamptz NOT NULL
);
CREATE INDEX IF NOT EXISTS "IX_VehicleAudit_VehicleId" ON public."VehicleAudit" ("VehicleId");
COMMIT;
