# ApexERP — Platform Admin Dashboard Live Data Report

## 1. Purpose

Remove hardcoded, mock, placeholder and fabricated business/security metrics from the Platform Admin Dashboard (`/platform-admin/dashboard`) and display only data obtained from existing backend APIs or verified runtime configuration.

Scope: **frontend only**. No backend C#, database, migration, endpoint, DTO, route or navigation changes.

## 2. Repo state before change

- Branch: `feature/demo-stabilisation`
- HEAD: `3410d58 ui edge cases`
- Working tree: clean (no modified/untracked files)

## 3. Mock and fabricated values removed

| Previous value | Location | Action |
|---|---|---|
| `24 Organizations` | Total Active Tenants KPI | Replaced with live count of active tenants from `GET /api/Tenant` |
| `+3 this month` | Total Active Tenants KPI | Removed (no historical data source) |
| `$48,250` | Platform MRR KPI | Card removed (no billing aggregation endpoint) |
| `+12.4% vs last mo` | Platform MRR KPI | Removed with the card |
| `38 Active Plans` | Active Subscriptions KPI | Replaced with `activeSubscriptions` from `GET /api/Tenant/metrics` |
| `Tier 1 Enterprise: 16` | Active Subscriptions KPI | Replaced with distinct plans in use calculated from `GET /api/Tenant` |
| `RS256 Asymmetric` | Auth & Key Vault KPI | Replaced with the `alg` claim of the issued access token |
| `4096-bit SecureVault` | Auth & Key Vault KPI | Removed (no key-size metadata is exposed) |
| `Verified` (always shown) | Auth & Key Vault KPI | Replaced with `Verified` / `Attention` / `Unavailable` based on the actual security result |
| `RS256 (RSA-SHA256)` | Security card | Replaced with the token `alg` claim or `Unavailable` |
| `CSharpAuthServer` | Security card | Replaced with the token `iss` claim or `Unavailable` |
| `ERP` | Security card | Replaced with the token `aud` claim or `Unavailable` |
| `Platform Admin` (role fallback) | Security card | Replaced with `Not available` when the user has no roles |
| `Standby / Dev Mode` | Security status | Removed (invented label) |
| SecureVault / RS256 enforcement paragraph | Security card description | Replaced with the verified status message from the API |

## 4. Existing APIs and services reused

| Service / API | Verified shape | Dashboard use |
|---|---|---|
| `TenantProvisioningService.getProvisioningMetrics()` — `GET /api/Tenant/metrics` | `totalRegistered`, `pending`, `inProgress`, `failed`, `completed`, `activeSubscriptions`, `isLive` | Registered tenants, active subscriptions |
| `TenantProvisioningService.getTenantDirectory()` — `GET /api/Tenant` | `TenantQueueItemDto[]` including `isActive`, `planName`, `planCode`, `subscriptionStatus` | Active tenant count, distinct plans in use |
| `AuthService.getSecurityStatus()` — `GET /api/Security/status` | `ApiResponse<string>`; the key-check result is the `data` string | Cryptographic status badge and description |
| `AuthService.token()` / `AuthService.roles()` | Signed access token (`alg`, `iss`, `aud`) and user roles | Algorithm, issuer, audience and role context |

### Security status finding

`GET /api/Security/status` returns an HTTP success with `succeeded: true` even when a key check fails; the failure is carried in the returned string (for example `RSA private key not found`). The dashboard therefore evaluates the message content:

- contains `valid` and `passed` → **Operational** (success severity)
- any other returned message → **Degraded** (warning severity)
- request failure/empty result → **Unavailable** (neutral severity)

This prevents the dashboard from reporting Operational while keys are broken.

## 5. Values displayed after the change

| KPI | Value | Supporting text | Badge |
|---|---|---|---|
| Active Tenants | Count of tenants with `isActive = true` | `{totalRegistered} registered` | `Live` / `Unavailable` |
| Active Subscriptions | `activeSubscriptions` from tenant metrics | `{n} plan(s) in use` (distinct active plans) | `Live` / `Unavailable` |
| Auth & Key Vault | Token `alg` claim | Security result label | `Verified` / `Attention` / `Unavailable` |

Display rules applied:

- API data unavailable → `Unavailable` (never `0`, never a demo number).
- A genuine `0` from the API is rendered as `0`.
- Requests in progress → `Loading…` / `Checking…`.
- API failures preserve loading/error state without fabricated figures.

## 6. Metrics/claims removed because no supporting API exists

- **Platform MRR** and revenue growth — no billing aggregation or historical revenue endpoint exists. Per-tenant `billingPlanPriceSnapshot` and `billingCycle` are snapshots and would require new normalisation/business logic.
- **Tenant growth (`+3 this month`)** — no historical tenant snapshots.
- **Tier 1 Enterprise count** — the data model has no subscription tier concept.
- **4096-bit SecureVault key size** — no key metadata endpoint exposes key size.
- **Static cryptographic claims** (RS256, CSharpAuthServer, ERP) — now sourced from the issued token, or shown as `Unavailable`.

## 7. Files changed

| File | Change |
|---|---|
| `Frontend/Web/src/app/features/saas/admin/dashboard/platform-admin-dashboard.component.ts` | API-backed signals/computed metrics, JWT claim decoding, security result evaluation, loading/error handling, removal of mock values |
| `Frontend/Web/src/app/features/saas/admin/dashboard/platform-admin-dashboard.component.html` | KPI binding, verified security rows, real status badge, neutral description; navigation markup untouched |
| `Frontend/Web/src/app/features/saas/admin/dashboard/platform-admin-dashboard.component.spec.ts` | New component tests (live data, zero vs unavailable, failure states, security failure string, missing claims, loading, navigation) |
| `Frontend/Web/src/app/layout/platform-admin-layout/platform-admin-layout.component.html` | Header badge simplified from `Scope: Platform Global (Root) / Admin Workspace` to the single label `Platform Administration` (shield icon retained) |
| `ApexERP-Platform-Admin-Dashboard-Live-Data-Report.md` | This report |

No backend files were modified. No database schema, migration, API contract, route or navigation changes were made.

### 7.1 Platform Admin header badge

The redundant scope badge `Scope: Platform Global (Root) / Admin Workspace` was replaced with the meaningful single label **Platform Administration**. The badge keeps its existing `context-scope-badge admin-scope-badge` styling and shield icon, and no other layout, navigation or CSS was changed.

## 8. Remaining limitations

- Active tenant count depends on `GET /api/Tenant`, which returns the tenant directory; the metrics endpoint only exposes the registered total.
- Plan usage counts distinct `planName`/`planCode` values among tenants with `subscriptionStatus = Active`; it is not a billing aggregation.
- MRR/ARR cannot be shown until a billing aggregation endpoint exists.
- Key size / vault metadata cannot be shown until the backend exposes it.
- `Testing/Audit-Reports/Report_B_Complete_ERP_Screen_Inventory.md` is a historical audit snapshot and still mentions ARR/MRR dashboard summaries; it has not been rewritten.

## 9. Test results

Commands:

```
node .\node_modules\typescript\bin\tsc --noEmit -p tsconfig.app.json
npx.cmd ng test --watch=false --include="src/app/features/saas/admin/dashboard/platform-admin-dashboard.component.spec.ts"
npx.cmd ng test --watch=false --include="src/app/layout/platform-admin-layout/platform-admin-layout.component.spec.ts"
git diff --check
```

Results:

- TypeScript: clean (no output).
- Dashboard spec: **9 passed** (live data, figures not confused, zero vs unavailable, API failure, security failure string, missing claims, malformed token, loading state, navigation).
- Platform Admin layout spec: **2 passed**.
- `git diff --check`: clean.
- Not run: full Angular test suite (single-spec runs only in this environment).
