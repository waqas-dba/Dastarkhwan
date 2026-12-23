# Dastarkhwan — Development Configuration & Manual Testing Guide

_Written 2026-12-10 for Waqas. Covers: how the two halves are configured in dev, how to start everything, why signup showed "Something went wrong", and a step-by-step manual test script._

---

## 1. What you are running

| Piece | Repo / folder | Tech | Dev address |
|---|---|---|---|
| Backend API | `waqas-dba/Dastarkhwan` (project `Dastarkhwan.Web`) | .NET 10 + PostgreSQL | https://localhost:5000 · http://localhost:5001 |
| Frontend SPA | `waqas-dba/Dastarkhwan-Web` | React + Vite | http://localhost:5173 |

Key design fact: the API has **no `/api` prefix** — routes are root-level (`/identity`, `/store`, `/catalog`, `/orders`, `/s/...`). In production the SPA is served from the **same origin** as the API, so it needs no configuration. In dev, the two run on different ports and Vite **proxies** the API paths from 5173 to the API (see `vite.config.ts` in Dastarkhwan-Web). The proxy is dev-only.

Prerequisites on your machine: **.NET 10 SDK**, **Node.js (LTS) + npm**, **PostgreSQL** running locally.

---

## 2. Database setup (once)

1. Create the login role and database the API expects (names from `appsettings.json`):

   ```sql
   CREATE USER dastarkhwan WITH PASSWORD '<your dev password>';
   CREATE DATABASE dastarkhwan_db OWNER dastarkhwan;
   ```

2. ~~Create the RLS application role~~ — **not a dev step.** Development connects as the owner role from step 1, and the RLS interceptors (§3) work with it directly; pre-tenant reads/writes (signup, business creation, membership checks) run in the backend's RLS system scope by design. `docs/database/sql/create-app-role.sql` belongs to the **production** SEC-01 activation checklist only — running it in dev is harmless but pointless, and it is *not* what makes dev login/onboarding work.
3. Give the API its connection string **without editing committed files** — use an environment variable or user-secrets:

   ```
   ConnectionStrings__Default = Host=localhost;Database=dastarkhwan_db;Username=dastarkhwan;Password=<your dev password>
   ```

   (There is a placeholder in `appsettings.json` marked `<redacted>` — it is not a real credential; the env var overrides it.)

---

## 3. Backend configuration (Development)

Start it:

```
dotnet run --project Dastarkhwan.Web
```

What Development mode does for you automatically:

- **Migrations apply at startup** — all module databases/schemas are created/updated on first run. Watch the console: EF Core SQL is logged at Information level in Development, so you can see exactly what ran.
- **RLS interceptors ON** (`appsettings.Development.json` sets `Access:Rls:Enabled: true`) — this is deliberate dev/production parity: tenant queries behave exactly as they will after production activation, with the owner connection from §2 (no separate app role needed in dev). The shipped default in `appsettings.json` stays `false`; production activation remains your separate checklist decision. (Fixed 2026-12-10: business creation and the membership checks originally failed under this posture with SQLSTATE 42501 / "You are not a member of this tenant" because the pre-tenant provisioning and membership lookups did not enter the RLS system scope the design prescribes — they do now. The same defect also emptied "my businesses", broke tenant switching, and silently dropped the `tenant_id` claim from sign-in tokens, which surfaced on the dashboard as "This request needs a scope…" — all fixed in the same change. A fresh database + fresh user now completes signup → business → store → dashboard (including after reload and re-login) with no database workarounds such as `NO FORCE`.)
- **Cookie session on localhost** — the normal setup is the Vite proxy (§4): the browser only talks to `http://localhost:5173`, so SPA and API are same-origin and `Identity:CookieSession:CrossSite` stays `false` (cookie is `SameSite=Lax`). `RequireSecure: true` is fine on localhost — it is a potentially trustworthy origin, so browsers accept and send `Secure` cookies over `http://localhost`. It breaks only on a **LAN IP over plain HTTP** (e.g. a phone at `http://192.168.x.x:5173`): not trustworthy, the `Secure` cookie is dropped and remember-me dies — test via localhost or HTTPS instead. Only if you bypass the proxy and call the API origin directly from the SPA (split-origin, `VITE_API_BASE_URL` set) do you need `CrossSite: true` **and** `RequireSecure: true` **and** an HTTPS API URL (cookie becomes `SameSite=None; Secure`; startup refuses `CrossSite` without `RequireSecure`). Production keeps Lax + `RequireSecure: true`. See the commented template `Dastarkhwan.Web/appsettings.Development.example.json`.
- **Email**: signup verification is by **email only**. In dev there is no real mailbox — the Console email sender prints the message to the **API console log** as a `DEV ONLY EMAIL (not sent)` block. To verify a test account: register in the frontend, switch to the API console window, copy the full `Link :` line from that block (`http://localhost:5173/verify-email?token=...`) and open it in the browser. Forgot-password links appear the same way (`/reset-password?token=...`). The full token is in the log **only** in Development; outside Development no token, link, or recipient is ever logged. (Automated tests may instead set `Dev__EnableTokenEndpoints=true` and read `GET /dev/verification-token?email=...` / `GET /dev/password-reset-token?email=...` from loopback — Development-only, opt-in, and not needed for a manual retest. See `DEVELOPMENT_SETUP.md`.)
- **Platform admin seed (optional)**: seeding is off by default and creates the **first** platform admin only. Set all four via environment variables (never commit the password, never in Production), then restart the API:
  ```
  Identity__Seed__Enabled=true
  Identity__Seed__AdminEmail=you@example.com
  Identity__Seed__AdminPassword=YourStrongPassword
  Identity__Seed__AdminMobile=03xxxxxxxxx
  ```
  `AdminMobile` is required — without it the seeder refuses. The seed is create-only: if that email already exists, changing the variables later does **not** change the password (use Forgot password instead). After the admin exists, remove `Identity__Seed__Enabled`.
  **Sign-in (MFA optional, D-145):** open **http://localhost:5173/platform/login** (staff only; not linked from public pages) and sign in with email + password. An authenticator app is **optional** in Development (`Identity:PlatformTotp:RequireMfa` defaults false; Production configuration sets it true). To add one anyway, use **"Set up my authenticator"** on the sign-in page: scan the QR code (or type the setup key) into an authenticator app (Google/Microsoft Authenticator), then enter the 6-digit code it shows. **No code is sent by email or SMS** — the app generates the codes. Once enrolled, every sign-in needs the code.
  **Forgot password** on the staff sign-in page returns you to the staff sign-in after the reset (the link in the API console carries `&return=platform`). Reset links stay valid for **24 hours**.
  **More platform admins** are never seeded and never self-register: the person registers a normal account, then an existing admin adds them in the platform portal (**Users** page shows their ID → **Members & roles** → Add member → assign role). They sign in with email + password; authenticator setup is optional for them too.

Ports (from `Properties/launchSettings.json`): **HTTPS 5000, HTTP 5001**. Remember this pair — it matters in §5.

---

## 4. Frontend configuration (Development)

```
cd Dastarkhwan-Web
npm install        # first time only
npm run dev        # http://localhost:5173
```

- `.env` / `VITE_API_BASE_URL`: **leave it empty** for the normal setup. Empty means "same origin", and in dev the Vite proxy supplies the API. Only set it (e.g. `http://localhost:5000`) if you deliberately host the SPA separately from the API without the proxy.
- Open **http://localhost:5173** — not the `dist/` build, not `npm run preview` — while testing, so the proxy is active.

---

## 5. Why signup said "Something went wrong. Please try again."

That exact sentence is the app's **generic fallback** — it appears when a request never receives a proper HTTP response at all (network-level failure). It is *not* a validation message from the server; a real server refusal shows a specific message (e.g. "Please check the details…", "You do not have permission…").

So the error means: **the browser could not reach the API.** The checklist, in order:

1. **Is the API running?** Start §3 first, keep its window open, confirm it finishes startup without exceptions.
2. **Port mismatch (the known trap — fixed):** the backend serves **HTTPS on 5000** and plain HTTP on **5001**, and 5001 redirects everything to HTTPS. The Vite proxy therefore targets `https://localhost:5000` *through* the proxy with `secure: false` (the browser only ever talks to 5173). This is already fixed in `Dastarkhwan-Web` (remote `0482e10` and later) — if you still see this failure, your frontend checkout is older than the fix: pull `Dastarkhwan-Web` and restart `npm run dev`.
3. **Are you on http://localhost:5173?** Opening the built files or another port bypasses the proxy.
4. **Database up?** If PostgreSQL is stopped or the connection string is unset, the API fails at startup — check its console.
5. **Confirm in the browser:** F12 → Network tab → repeat signup → click the `/identity/...` request. "Failed to load response data" / connection refused = reachability (steps 1–3). A response with a status code = the API answered; read its message instead.

The second issue you reported — **forms not responsive** — has also been assigned to the frontend team (audit + fix at mobile widths, ~360–414 px, since mobile is the primary device).

---

## 6. Manual test script (golden paths)

Do these in order on a fresh dev database; each step should pass before the next.

**Platform & account**
1. Register a business owner: **email + mobile are both mandatory**; either can be used to log in later. Verify the account via the link in the API console log (§3).
2. Log in with the **mobile number** as well as the email — both must work.
3. Apply the **launch data pack** (plans + entitlements) — without it, branch creation and ordering fail closed by design. Files: `~/workspace/goals/dastarkhwan-mvp-launch-program-interface-launch-data-ci/files/` (`launch-data-01…` SQL first, then the role refresh). Note: the pack's PKR plan prices are placeholders — fine for dev testing.
4. (Optional) Log into the platform portal with the seeded admin (§3) and confirm the tenant appears.

**Tenant setup**
5. Complete onboarding. The **business type step is required** — pressing Continue without choosing shows "Please choose the kind of business…" and stays on the step (every step validates before moving on; the mobile number is checked at its own step). The shop and first branch are created as **Draft**: after onboarding, go to **My shop → Start shop**, then open the branch and click **Open branch** — until both are done the public shop page does not exist yet and customers cannot order.
6. Add a **second branch** (Branches → Add branch; needs the `store.max_branches` entitlement from step 3), set its delivery fee and order types, and Open it too.
7. Build the menu in **Menu builder** (one shared menu for all branches; there is **no publish step — changes are live immediately**): add a group, then foods with the 4-field form (photo, name, price, group). Reorder foods with the **↑/↓ buttons** (the food visibly moves and stays after reloading). Flip a food to **Finished today** and back to Selling.
8. Branch differences: in the menu builder switch the view to the second branch, give one food a **different price** there and mark another **Not sold at this branch**. Switch back to the shared menu — it must be unchanged. The branch's public page shows the branch price and hides the not-sold food.
9. Tables: **Tables → set up 4 tables** in one step, **Make QR** for each, and open the **print view** ("Print all codes") — each card shows shop name, table number, QR and link.
10. Team: register two more users, then **Your team → add by account number** (each person finds their account number in **Settings**) and give one the **Manager** job and the other the **Waiter** job. People rows show their job badges. (Existing tenants created before the role refresh: run the launch pack's role-refresh SQL — it also grants the Owner `discounts.approve`, without which the owner cannot assign the Manager job.)

**Customer flows (use a phone or DevTools device toolbar, §7)**
11. Open the public storefront `/s/{your-store-slug}` — an **order-type popup** asks Delivery or Pickup (only the types that branch offers; dine-in shows a "scan the table QR" hint). Choose one; the menu shows that branch's prices. Reopening the shop **remembers the choice** (no popup); the pill at the top switches Delivery/Pickup **without emptying the cart**.
12. Place a **delivery order**: checkout shows items + delivery charge + service charge + tax, and the total matches the confirmation. At the second branch the overridden price is charged and the not-sold food is absent.
13. Place a **pickup order** the same way (no delivery charge).
14. Scan/open a **table QR**: **no popup**, the table is locked ("ordering for Table N"), the guest gives name + mobile once (no account), orders, and **See my bill** shows the running bill including the service charge. The order appears on the waiter's table bill (step 16).

**Roles (sign in as each person)**
15. **Manager**: nav has Home/Orders/New order/Tables/Menu items/Menu builder/Customers/Reports/Your team/Settings — **no** My shop, Branches, Shop look, Web address, Plan & bills or Kitchen. The manager can edit menu prices in the menu builder. Typing a hidden address (e.g. `/app/subscription`) shows a plain "You don't have access to this…" page.
16. **Waiter**: nav is exactly **Home/Orders/New order/Tables/Settings**. On Tables, open a table and pick **"Me (your name)"** as the waiter; the floor shows it under "My tables". Guest table orders (step 14) merge onto that bill.

**Look & address**
17. **Settings → Appearance**: switch to **Dark** (workspace stays readable), pick a **custom app colour**, then back to green and Light. The customer shop page always stays light with the shop's own colours. There is **no language toggle anywhere** — the product is English only.
18. **Web address**: the shop web address card shows your `/s/{slug}` link with a working **Copy** button. The **pricing page** lists what each plan includes (delivery/dine-in/takeaway/WhatsApp, branches, shop colours). The **domains page** says honestly that pointing your own domain at the shop is not live yet — customers keep using the free `/s/` address.

**Staff flows**
19. In the tenant workspace, the new-order notification appears for staff; move the order through its statuses to completion (for delivery: assign a rider, mark delivered).
20. Apply an order-level discount (needs the `orders.discount` permission from the launch pack role refresh) — totals must recompute.
21. Open the day-end/report view and confirm the day's orders are counted.

**Negative checks (should fail politely, with a specific message — never the generic one)**
22. Register again with the same email/mobile → duplicate message.
23. Log in with a wrong password → clear refusal, no hint which field was wrong.
24. Try creating a second store for the same tenant → refused.
25. **Stop the backend** and submit the register form → "We could not reach the server. Please try again in a moment." (not an internet message — your internet is fine, the server is down). With the device itself offline the message is "No internet connection. Check your connection and try again." Restart the backend afterwards.

---

## 7. Responsive / mobile testing

- Chrome DevTools → **Device Toolbar (Ctrl+Shift+M)** → test at 360×740 (small Android), 390×844 (iPhone), 768×1024 (tablet), then full desktop.
- Every form (signup, login, onboarding wizard, store/branch/menu forms, checkout) must stack vertically with full-width inputs and reachable submit buttons — no horizontal scrolling, no clipped fields.
- Throttle under DevTools → Network → "Slow 4G" once per main flow; the storefront should stay usable and not jump around as content loads (the CLS fix in progress targets exactly this).

---

## 8. Automated checks (when you want them)

Frontend (in `Dastarkhwan-Web`):
```
npm run build     # strict typecheck + production build
npm run lint      # ESLint
npm test          # Vitest unit tests
```
Plus the Playwright suite in `e2e/` for end-to-end flows.

Backend: CI on GitHub runs the full suite per push (per-module jobs with test-count floors). Locally, run the test project for the module you touched rather than the whole suite.

---

## 9. Troubleshooting quick table

| Symptom | Most likely cause | Check |
|---|---|---|
| "Something went wrong. Please try again." anywhere | Browser can't reach the API | §5 checklist — API running? port 5000/5001 trap? on 5173? |
| API exits during startup | DB unreachable, connection string unset, or migration failure | API console; §2 |
| Logged in but everything is empty/forbidden in dev | Stale backend build (pre-2026-12-10 RLS system-scope fix), or the launch data pack not applied | Pull the latest backend, restart the API; then check the launch-pack row below |
| Branch creation / ordering refused | Launch data pack not applied (entitlements fail closed) | §6 step 3 |
| Verification link never arrives | Dev sender logs to console, not a mailbox | API console log (§3) |
| Cookie/login doesn't stick | LAN-IP plain-HTTP origin drops the `Secure` cookie, or split-origin without `CrossSite` | Use http://localhost:5173 with the proxy (§4); direct split-origin needs `CrossSite: true` + `RequireSecure: true` + HTTPS API (§3) |

---

_Companion reports: completion program — `~/workspace/Dastarkhwan-Completion-Program-Report-2026-12-09.md`; launch data pack — the goal files folder in §6 step 3._
