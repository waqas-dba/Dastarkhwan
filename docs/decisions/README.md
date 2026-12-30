# Decision index (reset 2026-12-17, E-16)

Where decisions live, in order of authority for their range:

- Root `decisions.md` — D-001…D-102, then D-152…D-154 (full text). Append-only historical log.
- This folder, one file per decision — D-115…D-151 and D-155…D-171 (Dec 14–17 binding rules, recorded 2026-12-17). D-152…D-154 have pointer files here; their full text stays in root `decisions.md`.
- `docs/decisions/decisions.md` — duplicate historical copy. Do not read it for current truth; do not add to it.

Known holes, stated honestly: **D-103…D-114 were never minted** — they do not exist in root `decisions.md` or anywhere else; the numbering jumps D-102 → D-152 in root and D-102 → D-115 across logs. Do not cite them. D-146 has lettered parts A/B/C/F (D/E were never minted).

D-165–D-170 are the 2026-12-17 owner-ruling capture / docs reconciliation
(MVP-22 + OB-12), minted in a parallel tree as D-155–D-160 and renumbered
at integration because the storefront E-16 reset landed D-155…D-164 first:
delivery zones circle+polygon and no-zones fail-closed (D-165), View Hours
popup / no timetable page + mandatory city/branch (D-166, hours leg amended
2026-12-17 20:03 PKT), WhatsApp persist-first (D-167), permissive activation
+ truthful readiness and D-146F supersedes D-026 (D-168), lightweight
suspicious-order queue (D-169), and the Dec 13–17 retrospective ruling index
(D-170). D-171 (WhatsApp handoff entitlement + receipt snapshots, Q-02/Q-03) was minted in the storefront tree as D-165 and renumbered at final integration. D-172 (printer MVP) and D-173 (Printing module extraction, superseding D-172's no-new-module leg) have full text in root `decisions.md` and one-file index entries here (added 2026-12-20, MVP-08). D-174 (hybrid subscription + commission billing, Option A + D1–D9) has full text in root `decisions.md` (added 2026-12-25, BILL-02). D-175 (default plan auto-assignment at business creation + Kitchen board entitlement, reversing D-146F merchant selection) is recorded in this folder (2026-12-28). D-176 (commission trial billing: collection Option A + CT-01…CT-10, D1 slices kept and flagged, tab hidden while dark) has full text in [D-176-commission-trial-billing-ct01-ct10](D-176-commission-trial-billing-ct01-ct10.md) (added 2026-12-28). Next free number: **D-179**.

- [D-115-orders-verification-and-money-path](D-115-orders-verification-and-money-path.md)
- [D-116-cross-cutting-fixes](D-116-cross-cutting-fixes.md)
- [D-117-carried-register-r25](D-117-carried-register-r25.md)
- [D-118-order-money-completeness](D-118-order-money-completeness.md)
- [D-119-receipt-and-notifications](D-119-receipt-and-notifications.md)
- [D-120-delivery-completion](D-120-delivery-completion.md)
- [D-121-dine-in-ordering](D-121-dine-in-ordering.md)
- [D-122-launch-data-pack](D-122-launch-data-pack.md)
- [D-123-public-order-codes-and-role-templates](D-123-public-order-codes-and-role-templates.md)
- [D-124-b-round2-orders-store-internals](D-124-b-round2-orders-store-internals.md)
- [D-125-public-surface-and-payment-intent](D-125-public-surface-and-payment-intent.md)
- [D-126-dine-in-qr-plane-completion](D-126-dine-in-qr-plane-completion.md)
- [D-127-platform-support-and-tenant-history](D-127-platform-support-and-tenant-history.md)
- [D-128-bfix-round6-privacy-import-copy-minor-cluster](D-128-bfix-round6-privacy-import-copy-minor-cluster.md)
- [D-129-customer-self-cancel](D-129-customer-self-cancel.md)
- [D-130-reporting](D-130-reporting.md)
- [D-131-customer-management](D-131-customer-management.md)
- [D-132-bulk-menu-edits](D-132-bulk-menu-edits.md)
- [D-133-service-charges](D-133-service-charges.md)
- [D-134-store-branch-qr](D-134-store-branch-qr.md)
- [D-135-fluentvalidation-standardization](D-135-fluentvalidation-standardization.md)
- [D-136-httponly-refresh-cookie-session](D-136-httponly-refresh-cookie-session.md)
- [D-137-media-upload-storage](D-137-media-upload-storage.md)
- [D-138-whatsapp-order-message-composition](D-138-whatsapp-order-message-composition.md)
- [D-139-manual-payment-proof-url](D-139-manual-payment-proof-url.md)
- [D-140-storefront-theme-configuration](D-140-storefront-theme-configuration.md)
- [D-141-custom-domains](D-141-custom-domains.md)
- [D-142-polygon-delivery-areas](D-142-polygon-delivery-areas.md)
- [D-143-branch-price-availability-resolution](D-143-branch-price-availability-resolution.md)
- [D-144-link-preview-tags](D-144-link-preview-tags.md)
- [D-145-platform-mfa-optional](D-145-platform-mfa-optional.md)
- [D-146A-identity-access-contract-fixes](D-146A-identity-access-contract-fixes.md)
- [D-146B-store-catalog-media-contract-fixes](D-146B-store-catalog-media-contract-fixes.md)
- [D-146C-subscription-platform-reports-contract-fixes](D-146C-subscription-platform-reports-contract-fixes.md)
- [D-146F-plan-selection-and-no-plan-gating](D-146F-plan-selection-and-no-plan-gating.md)
- [D-147-b2-b9-contract-batch](D-147-b2-b9-contract-batch.md)
- [D-148-delivery-module-extraction](D-148-delivery-module-extraction.md)
- [D-149-payments-module-cod](D-149-payments-module-cod.md)
- [D-150-custom-domain-serving](D-150-custom-domain-serving.md)
- [D-151-urdu-removal](D-151-urdu-removal.md)
- [D-152-independent-review-round3](D-152-independent-review-round3.md)
- [D-153-branch-scoped-rbac](D-153-branch-scoped-rbac.md)
- [D-154-employee-management](D-154-employee-management.md)
- [D-155-storefront-design-reference](D-155-storefront-design-reference.md)
- [D-156-deals-discounts-one-price](D-156-deals-discounts-one-price.md)
- [D-157-permanent-product-deletion](D-157-permanent-product-deletion.md)
- [D-158-menu-builder-category-mandatory](D-158-menu-builder-category-mandatory.md)
- [D-159-mandatory-location-gate](D-159-mandatory-location-gate.md)
- [D-160-delivery-zones-boundary-map](D-160-delivery-zones-boundary-map.md)
- [D-161-table-ordering-scan-and-order](D-161-table-ordering-scan-and-order.md)
- [D-162-ui-density-standards](D-162-ui-density-standards.md)
- [D-163-separate-production-monitoring](D-163-separate-production-monitoring.md)
- [D-164-public-order-token-anti-spam](D-164-public-order-token-anti-spam.md)
- [D-165-delivery-zones-circle-polygon-no-zones-fail-closed](D-165-delivery-zones-circle-polygon-no-zones-fail-closed.md)
- [D-166-storefront-view-hours-popup-mandatory-city-branch](D-166-storefront-view-hours-popup-mandatory-city-branch.md)
- [D-167-whatsapp-persist-first-handoff](D-167-whatsapp-persist-first-handoff.md)
- [D-168-activation-permissive-readiness-truthful-d146f-supersedes-d026](D-168-activation-permissive-readiness-truthful-d146f-supersedes-d026.md)
- [D-169-suspicious-order-queue-lightweight](D-169-suspicious-order-queue-lightweight.md)
- [D-170-dec-13-17-rulings-retrospective-index](D-170-dec-13-17-rulings-retrospective-index.md)
- [D-171-whatsapp-handoff-entitlement-and-receipt-snapshots](D-171-whatsapp-handoff-entitlement-and-receipt-snapshots.md)
- [D-172-printer-module-mvp](D-172-printer-module-mvp.md)
- [D-173-printing-module-extraction](D-173-printing-module-extraction.md)
- [D-175-default-plan-auto-assignment-and-kitchen-board](D-175-default-plan-auto-assignment-and-kitchen-board.md)
- [D-176-commission-trial-billing-ct01-ct10](D-176-commission-trial-billing-ct01-ct10.md)
- [D-177-plan-billing-phase4-payment-safety](D-177-plan-billing-phase4-payment-safety.md)
- [D-178-pay-bill-sender-reference-compact-page](D-178-pay-bill-sender-reference-compact-page.md)
