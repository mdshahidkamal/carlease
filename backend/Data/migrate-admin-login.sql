-- Apply to the verified target database using the team's migration procedure.
-- PasswordHash contains an ASP.NET Core Identity password hash, never plaintext.
CREATE TABLE IF NOT EXISTS "AdminLogins" (
	"Id" uuid PRIMARY KEY,
	"Username" varchar(128) NOT NULL,
	"NormalizedUsername" varchar(128) NOT NULL,
	"PasswordHash" varchar(512) NOT NULL,
	"SecurityStamp" uuid NOT NULL,
	"MustChangePassword" boolean NOT NULL,
	"IsActive" boolean NOT NULL,
	"CreatedAtUtc" timestamp with time zone NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS "IX_AdminLogins_NormalizedUsername"
	ON "AdminLogins" ("NormalizedUsername");

CREATE TABLE IF NOT EXISTS "AdminSessions" (
	"Id" uuid PRIMARY KEY,
	"AdminLoginId" uuid NOT NULL REFERENCES "AdminLogins" ("Id") ON DELETE CASCADE,
	"SecurityStamp" uuid NOT NULL,
	"CreatedAtUtc" timestamp with time zone NOT NULL,
	"ExpiresAtUtc" timestamp with time zone NOT NULL,
	"RevokedAtUtc" timestamp with time zone
);

CREATE INDEX IF NOT EXISTS "IX_AdminSessions_AdminLoginId_ExpiresAtUtc"
	ON "AdminSessions" ("AdminLoginId", "ExpiresAtUtc");
