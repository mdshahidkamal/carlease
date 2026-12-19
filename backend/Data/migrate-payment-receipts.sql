-- Apply before deploying the payment receipt feature.
BEGIN;
CREATE TABLE IF NOT EXISTS "PaymentReceipts" (
	"Id" uuid PRIMARY KEY,
	"BookingId" uuid NOT NULL REFERENCES "Bookings" ("Id") ON DELETE RESTRICT,
	"PaidAmountDollars" numeric(12,2) NOT NULL CHECK ("PaidAmountDollars" > 0),
	"PaymentMethod" varchar(20) NOT NULL CHECK ("PaymentMethod" IN ('CASH', 'ZELLE', 'CREDIT_CARD')),
	"IssuedAtUtc" timestamptz NOT NULL,
	"IssuedByAdminId" uuid NOT NULL REFERENCES "AdminLogins" ("Id") ON DELETE RESTRICT,
	"ImageSvg" text NOT NULL,
	"PdfContent" bytea,
	"HtmlContent" text
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_PaymentReceipts_BookingId" ON "PaymentReceipts" ("BookingId");
COMMIT;
