# D-144 — Link-preview tags for shared links (Open Graph / Twitter cards) (2026-12-10)

Owner request: a shared store link must preview properly on WhatsApp/Facebook/X
(title, description, image). Crawlers run no JavaScript, so the SPA alone
cannot do this for dynamic store pages.

**Mechanism (standard SPA prerender pattern, server-side).**
`SharePreviewMiddleware` (Dastarkhwan.Web/SharePreview) sits in the core
pipeline after HTTPS redirection and before authentication/authorization
(branch/table page paths have no API endpoint, so the fallback authorization
policy would otherwise 401 them). It intercepts only GET/HEAD requests to
shareable page paths — `/s/{slug}`, `/s/{slug}/b/{branchCode}`,
`/t/{token}` — that are browser navigations (`Accept: text/html`) or known
preview crawlers (WhatsApp, facebookexternalhit, Twitterbot, …). API calls
are untouched: the SPA's fetch always sends `X-Requested-With`, and
non-crawler clients without an HTML Accept keep receiving the JSON profile
on `/s/{slug}` exactly as before.

**Data.** Tags are built only from the allow-listed public profile
(`IStorePublicProfile`, §D.10): store name, short/full description,
cover → logo → branded default image (`/og-default.png`, 1200×630, shipped
in the frontend `public/`). Branch links name the branch. Absolute
`og:image`/`og:url` come from `PublicStorefront:BaseUrl` when configured,
else the request scheme+host. Unknown/draft/suspended/non-public stores and
unknown branch codes get the generic brand preview in a 200 shell —
indistinguishable, no existence oracle (STR-FR-027). Table links never
resolve the token: generic preview, nothing leaks. Responses are
`Cache-Control: no-store` (STR-NFR-004 discipline) with a coarse per-IP
throttle, since the middleware bypasses the store.public endpoint limiter.

**Shell.** When the frontend build is deployed beside the API
(`wwwroot/index.html` — the planned same-origin hosting), the middleware
injects the tags into that shell (title replaced, static meta stripped, no
duplicates) so humans and crawlers get the same document. Without a shell
(development, Vite on its own origin) it serves a minimal HTML document
carrying the full tag set. Deployment note: copy the frontend `dist/` into
the API's `wwwroot/` (including `og-default.png`) for previews — and the
SPA itself — to be served same-origin; in split hosting, the static host /
reverse proxy must route crawler + HTML requests for `/s/*`, `/t/*` to the
API origin for per-store previews to appear.

**Frontend.** `index.html` carries static brand OG/Twitter tags (marketing
pages), `public/og-default.png` is the branded default card, and the
storefront sets tab title/meta at runtime from the loaded profile
(`src/lib/shareMeta.ts`).

**Limits.** WhatsApp/Facebook cache previews per URL on their side: a link
shared before this change (or before a cover image was set) may keep its
old/no preview until their cache expires or the URL changes (e.g. re-share
after adding a query parameter). Preview images must be publicly reachable
absolute URLs — branding already enforces absolute http(s) logo/cover URLs.

Verified: crawler-UA fetches against the real pipeline (WebHttp host) for a
store without cover (brand image), with cover+description (store image),
unknown store and table link (generic), API call still JSON;
`SharePreviewTests` 7/7; frontend Vitest 140/140, tsc/ESLint clean, build OK.
