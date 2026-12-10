# D-145 — Platform MFA optional; password-reset links live 24 hours (2026-12-10)

Owner decision (2026-12-10): "mfa make it optional" and the password-reset
expiry was too short. This supersedes the previous posture where platform
sign-in refused every admin who had not enrolled an authenticator.

**MFA optional, config-gated.** `Identity:PlatformTotp:RequireMfa`
(`PlatformTotpOptions.RequireMfa`, default `false`):

- Not enrolled + `RequireMfa=false` (Development/default): platform
  sign-in succeeds with email + password alone.
- Not enrolled + `RequireMfa=true`: sign-in is refused until enrollment
  completes — the previous behaviour. `appsettings.Production.json` ships
  `true`, so a live deployment demands enrollment; turning it off in
  production needs an explicit owner decision.
- Enrolled (either flag value): the 6-digit code is always required.
  Optional MFA never weakens an account that opted in. An enrolled flag
  with no stored secret is treated as corrupt state and refused, never
  silently downgraded to password-only.

Enrollment stays available from the platform sign-in page ("Set up my
authenticator"). TOTP sends no code by email/SMS: the setup screen shows a
QR code + setup key to add to an authenticator app, which then generates
the codes.

**Password-reset expiry.** `Identity:PasswordReset:TokenMinutes` 60 → 1440
(24 hours), aligned with the email-verification token lifetime
(`Identity:EmailVerification:TokenHours`). Still config-driven; validation
range unchanged (5–1440).
