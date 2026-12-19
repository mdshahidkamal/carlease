-- Apply to the non-production database before enabling booking lifecycle emails.
BEGIN;
CREATE TABLE IF NOT EXISTS "TransactionalEmailOutbox" (
	"Id" uuid PRIMARY KEY,
	"EventKey" varchar(320) NOT NULL,
	"BookingId" uuid NOT NULL REFERENCES "Bookings" ("Id") ON DELETE RESTRICT,
	"BookingReference" varchar(32) NOT NULL,
	"EventType" varchar(64) NOT NULL,
	"Recipient" varchar(320) NOT NULL,
	"Subject" varchar(255) NOT NULL,
	"Payload" text NOT NULL,
	"Status" varchar(20) NOT NULL DEFAULT 'PENDING' CHECK ("Status" IN ('PENDING', 'PROCESSING', 'SENT', 'FAILED')),
	"AttemptCount" integer NOT NULL DEFAULT 0 CHECK ("AttemptCount" >= 0),
	"CreatedAtUtc" timestamp with time zone NOT NULL,
	"NextAttemptAtUtc" timestamp with time zone NOT NULL,
	"ProcessingStartedAtUtc" timestamp with time zone,
	"SentAtUtc" timestamp with time zone,
	"SesMessageId" varchar(256),
	"LastError" text
);
CREATE UNIQUE INDEX IF NOT EXISTS "IX_TransactionalEmailOutbox_EventKey" ON "TransactionalEmailOutbox" ("EventKey");
CREATE INDEX IF NOT EXISTS "IX_TransactionalEmailOutbox_Status_NextAttemptAtUtc_CreatedAtUtc"
	ON "TransactionalEmailOutbox" ("Status", "NextAttemptAtUtc", "CreatedAtUtc");
COMMIT;
