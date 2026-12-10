# D-146B — Store/Catalog/Media contract-audit fixes (2026-12-10)

Owner authorized backend fixes for UI↔backend contract audit items 1, 5, 6, 9
(`Dastarkhwan-UI-Backend-Contract-Audit-2026-12-10.md`). Lane B; no schema
change, no migration — every item was closable on the existing model.

**1. Branding URLs.** `PUT /store/branding` now accepts the platform's own
uploaded-media URLs (`/media/files/{32-hex scope}/{guid}.{jpg|png|webp}`,
matched strictly to the upload shape) as well as absolute https URLs
(`StoreService.IsAcceptableBrandingUrl`). Before this, an uploaded logo/cover
could never save on an http/dev origin. Other schemes, protocol-relative and
arbitrary relative paths stay refused. The website URL stays absolute-https
only; its message no longer promises http.

**5. Branch QR / navigation.** The store/branch QR resolve now redirects a
branch scan to the SPA route `/s/{slug}/b/{code}` (was the JSON API path
`/s/{slug}/branches/{code}`). A browser/crawler navigation to that API path
(printed QRs from before the fix) 302-redirects to the SPA route in
`SharePreviewMiddleware`; API clients (X-Requested-With fetch, non-HTML
Accept) keep receiving JSON.

**6. Public payment methods.** `StorePublicBranchDto` projects
`paymentMethods { cashAtCounter, cashOnDelivery, manualTransfer }` from the
same toggle columns Orders enforces a stated intent against (D-125).
Booleans only — no account details. Checkout offers only enabled methods for
the chosen fulfilment type and sends that payment intent.

**9a. Publish warnings.** Zero-price warnings now ride
`CatalogMenuDto.warnings` on the publish response (the HTTP mapping dropped
the result-level channel). Other menu reads carry `warnings: null`.

**9b. Unpublish.** `POST /catalog/menus/{id}/unpublish` clears the published
pointer (snapshot rows + monotonic `PublishedVersion` kept as history; draft
untouched; idempotent). This is the exit for a menu that can no longer
re-publish (last sellable item removed) whose stale snapshot otherwise stayed
live forever.

**9c. Menus containing a product.** `GET /catalog/products/{id}/menus`
(catalog.view) lists exactly the menus placing the product.

**9d. Export/import modifiers.** Export gains a `Modifiers` column carrying
the active modifier-group spec as JSON (the import spec DTO's own shape);
the CSV importer reads it back into the staged row's spec, and an unreadable
cell is a staged row error, never a silent drop. Older files without the
column import as before; older importers ignore the column (its JSON cell is
not a price).

**9e. Concurrency stamps.** Full-replace updates (product, menu, section,
item, variant, modifier group, modifier) accept an optional
`concurrencyStamp`; DTOs for section/item/variant/group/modifier now expose
the row stamp (product/menu already did). A supplied stale stamp answers
409 `catalog.concurrency_conflict` instead of silently reverting another
editor. Null = legacy caller, no check; the existing EF concurrency tokens
(no migration needed — stamps were already columns) still arbitrate
simultaneous saves.

**9f. Media delete.** `DELETE /media/files/{tenantScope}/{fileName}` removes
an uploaded file: own-tenant scope only (foreign scope ≡ missing file, 404),
fresh `store.manage` OR `catalog.manage` permission required, idempotent
204. Deliberately NO automatic cleanup of replaced branding/product images:
there is no reference count and one file may be referenced from several
places, so delete-on-replace could break a live reference. Explicit delete
is the safe cleanup path; a future reference-tracking sweep can revisit.
