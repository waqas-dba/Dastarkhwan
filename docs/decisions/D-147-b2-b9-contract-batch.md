# D-147 — B2–B9 contract batch (mandatory features, captcha config, staff menu, public truth)

**Status:** Implemented 2026-12-11 (owner-authorized B2–B9 program; B1 landed
separately as the anonymous-public-order RLS fix). Frontend aligned in the
same round (Dastarkhwan-Web).

## Decisions

1. **B2 Mandatory features.** `SUB_Features.Mandatory` (migration
   `20261211190000_AddFeatureMandatory`, bool NOT NULL DEFAULT false).
   A mandatory feature must be present in every published plan version,
   assignment, tenant plan request, plan change and override set;
   violations refuse `subscription.mandatory_feature_missing`. Turning the
   flag on / creating mandatory while live plans lack it refuses
   `subscription.feature_mandatory_blocked`; deactivating a mandatory
   feature refuses `subscription.feature_mandatory`.
2. **B3 Trial truth.** `SubscriptionSummaryDto.trialAlreadyUsed` reports
   whether the tenant has ever consumed its one trial, so UI copy never
   promises a trial that will not start. (A pre-purchase signal before any
   subscription exists remains deferred.)
3. **B5 Cancellation semantics.** Cancelling a never-activated `Pending`
   episode is immediate and voids its invoice; scheduled cancellation
   voids future invoices at request time; `RenewAsync` refuses
   `subscription.cancellation_scheduled`; the latest episode governs
   (supersedes BL-3/D-066). Tenant alerts resolve on settle/void; the
   summary excludes inactive features. Pausing a plan
   (`PlanStatus.Inactive`) stops new sales only — existing subscribers
   still renew on the paused plan's newest published version.
4. **B4 Captcha configuration.** Public-safe
   `GET /identity/auth/captcha-config` (enabled/mode/provider/siteKey);
   provider + site key are options with startup validation; platform
   captcha failures propagate without account enumeration. The widget
   renders only when enabled — choosing a provider and supplying keys is
   an owner act; disabled means unchanged behaviour.
5. **B8 Platform/access truth.** `auth.mfa_enrollment_required` (403) is
   returned only after password + platform membership are proven;
   `AccessRoleDto.isProtected` is centralized in `AccessMapper`;
   platform domains list is paged (`StorePage`, breaking bare-array
   change); rejecting a payment requires a reason.
6. **B6 Catalog/store truth.** Sized display price = lowest size price;
   branch price override on a sized item refuses `catalog.validation`
   (single + bulk); export carries the effective description;
   `GET /store/branches/summary` is the slim branch list for
   `store.view`/`catalog.view` holders.
7. **B7 Staff menu + kitchen.** `GET /catalog/published-menu?branchId=`
   serves staff (`catalog.view`/`orders.create`/`orders.update`), 404
   `catalog.menu_not_published` when nothing is published; `*.manage`
   implies `*.view` in `AccessService`; Manager gains
   `kitchen.view/update`, Cashier gains `tables.view` in role templates
   (existing tenants need `docs/database/sql/role-template-refresh-b7.sql`,
   prepared, owner-approved before applying). Kitchen queue returns
   `{orders,totalCount,hasMore,cap=100}` (breaking); staff activity
   carries `displayName`; summary range guard is 366 days.
8. **B9 Public truth.** Public branch carries
   `deliveryAreaType`/`deliveryPolygon`; receipt carries `branchCode`
   (WhatsApp matching by code, public DTO stays Guid-free — deliberate);
   table validate adds session status/open-session and tax/service/
   delivery rates; `/qr/table/*` rate limit 20→120/min/IP; a receipt
   survives the store going unpublic (status/cancel keep their gate);
   public order body cap 16KB→512KB.

## Consequences / owner acts

- Apply migration `20261211190000_AddFeatureMandatory` via normal
  startup/migrate on the owner database.
- Approve + apply `role-template-refresh-b7.sql` for existing tenants
  (new tenants get the templates automatically).
- Choose captcha provider + keys to enable the widget; until then
  captcha stays disabled and login is unchanged.
