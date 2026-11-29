# ApexERP — Inventory Replenishment Engine: Draft PR Specification

## 1. Executive Summary and Architecture

This document defines the architecture, data contracts, shortage assessment rules, security controls, and lifecycle invariants for the **Unified Inventory Replenishment Engine** in ApexERP.

ApexERP consolidates all replenishment and shortage-resolution logic into **ONE shared replenishment engine** located in:
- Abstraction: `ERP.Application.Features.Inventory.Replenishment.IInventoryReplenishmentEngine`
- Implementation: `ERP.Application.Features.Inventory.Replenishment.InventoryReplenishmentEngine`
- Controller: `API.Features.Domain.ReplenishmentController`
- Frontend: `InventoryService` (`assessReplenishment` and `createReplenishmentPurchaseRequisition`)

The engine provides a single authoritative entry point for:
1. Evaluating stock availability, active reservations, quarantine holdings, expired batches, and open purchase order supply.
2. Generating genuine, persistent **Draft Purchase Requisitions (Draft PR)** within the existing Procurement module without duplicating procurement workflows, entities, or database tables.

```
+---------------------------------------------------------------------------------------+
|                                    DEMAND SOURCES                                     |
|  - Sales Shipment / Dispatch Shortages                                               |
|  - Sales Orders (Future Scenario A & B)                                               |
|  - Inventory Planning / Min-Max (Future Scenario C)                                  |
|  - Manual Replenishment Assessments                                                   |
+-------------------------------------------+-------------------------------------------+
                                            |
                                            v
+---------------------------------------------------------------------------------------+
|                     SHARED INVENTORY REPLENISHMENT ENGINE                             |
|                 (IInventoryReplenishmentEngine / ReplenishmentController)             |
|                                                                                       |
|  1. Scope Validation (TenantId, CompanyId, BranchId, WarehouseId)                    |
|  2. Stock Availability Assessment:                                                    |
|     * Physical On-Hand Stock                                                          |
|     * Deduct Expired Batches (ExpiryDate <= AsOfDate)                                 |
|     * Deduct Active Allocations (QuantityAllocated)                                   |
|     * Deduct Quarantine Holdings (QuantityQuarantine)                                 |
|     * Add Approved Open PO Supply (po.CompanyId == companyId && po.Status == Approved) |
|     * Anti-Double-Counting Reconciliation (max(balance.OnOrder, po.Outstanding))       |
|  3. Shortage Calculation:                                                             |
|     * Shortage = max(0, RequiredQty - NetAvailableStock)                              |
+-------------------------------------------+-------------------------------------------+
                                            |
                                            v
+---------------------------------------------------------------------------------------+
|                         EXISTING PROCUREMENT MODULE                                    |
|                      (IPurchaseRequisitionService)                                    |
|                                                                                       |
|  * Persistent Requisition Entity: PurchaseRequisitions & PurchaseRequisitionItems     |
|  * Status: Strictly Draft (PurchaseRequisitionStatus.Draft)                          |
|  * Zero Inventory Balance Deduction or Movement                                       |
|  * Zero Automatic PO Generation or Supplier Commitment                                |
|  * Preserves Existing Procurement Approval Matrix and Audit Trail                     |
+---------------------------------------------------------------------------------------+
```

---

## 2. Multi-Tenancy and Organizational Scope Boundaries

The engine enforces strict organizational isolation at every layer:

| Boundary | Enforcement Mechanism | Failure Behavior |
| :--- | :--- | :--- |
| **Tenant** | Filtered by `authResult.TenantId` from the caller's JWT claims. Master data and transactions from other tenants are unreachable. | Request rejected / 401 Unauthorized / 403 Forbidden |
| **Company** | Validated via `ValidateScopeAccess(companyId, branchId)`. PO supply queries strictly filter by `po.CompanyId == companyId`. Warehouses must belong to `companyId`. | 403 Forbidden / KeyNotFoundException |
| **Branch** | Validated via `ValidateScopeAccess(companyId, branchId)`. Requisitions are created under the requesting branch. | 403 Forbidden |
| **Warehouse** | Warehouse must belong to the authorized tenant and company. Inactive or deleted warehouses are rejected. | KeyNotFoundException / InvalidOperationException |

### Critical Bug Resolution: Cross-Company PO Supply Isolation
In legacy planning routines, purchase order queries previously filtered by `po.TenantId == tenantId && po.Status == Approved` without enforcing `po.CompanyId == companyId`. This allowed Company B's purchase order supply to erroneously satisfy Company A's shortages within the same tenant. The shared engine strictly queries:
```csharp
po.TenantId == tenantId &&
po.CompanyId == companyId &&
po.Status == PurchaseOrderStatus.Approved
```
Company boundaries are now strictly defended.

---

## 3. Stock Availability and Four Independent Assessment Calculation Methods

The engine supports four independently selectable assessment calculation methods alongside manual item demand. All methods share a consistent definition of **Stock Position** and **Net Available Stock**.

### 3.1 Stock Availability Calculation Model

The engine calculates net availability using the following authoritative mathematical model:

#### Step 1: Eligible On-Hand Stock
Physical stock on hand from `InventoryBalance.QuantityOnHand`, adjusted for batch tracking and expiry:
$$\text{EligibleOnHand} = \max(0, \text{QuantityOnHand} - \text{ExpiredBatchQuantity})$$
Where `ExpiredBatchQuantity` is the sum of quantities in `Batches` where `ExpiryDate <= (AsOfDate ?? UtcNow).Date`. Batches expiring on or before the effective assessment date are strictly excluded from eligible stock.

#### Step 2: Uncommitted Available Stock
Allocations and quarantine holdings are deducted from eligible on-hand stock and clamped at zero:
$$\text{UncommittedStock} = \max(0, \text{EligibleOnHand} - \text{QuantityAllocated} - \text{QuantityQuarantine})$$

#### Step 3: Approved Open PO Supply & Anti-Double-Counting
Only active, approved Purchase Orders matching both the caller's tenant and company (and warehouse branch where branch-scoped) contribute to incoming supply:
- Maintained balance on order: `InventoryBalance.QuantityOnOrder`.
- Outstanding approved PO lines:
  $$\text{PoLineOutstanding} = \sum (\text{item.Quantity} - \text{item.ReceivedQuantity})$$
  for all active line items in `PurchaseOrders` where `Status == PurchaseOrderStatus.Approved`, `IsActive == true`, `CompanyId == companyId`, and `TenantId == tenantId`.
- Anti-Double-Counting Reconciliation:
  $$\text{EffectiveQuantityOnOrder} = \max(\text{QuantityOnOrder}, \text{PoLineOutstanding})$$

#### Step 4: Net Available Stock & Stock Position
$$\text{NetAvailableStock} = \text{UncommittedStock} + \text{EffectiveQuantityOnOrder}$$
$$\text{StockPosition} = \text{NetAvailableStock}$$
*Calculation Consistency Invariant*: `StockPosition` is explicitly defined as `NetAvailableStock` across all planning and threshold calculations.

---

### 3.2 Four Independent Assessment Calculation Methods

The engine supports four independently selectable calculation methods via `ReplenishmentAssessmentRequest.Method`:

#### Method 1 — Confirmed Sales Order Shortage (`ConfirmedSalesOrder`)
Calculates replenishment demand strictly from eligible confirmed Sales Orders using the simplified replenishment calculation.
- **Eligibility**: Only orders with `Status == SalesOrderStatus.Confirmed`, `IsActive == true`, `TenantId == tenantId`, and `CompanyId == companyId` (and matching `BranchId` if the target warehouse is branch-scoped).
- **Exclusions**: Orders in `Draft`, `Submitted`, `Cancelled`, `Rejected`, or `Fulfilled` status do **not** contribute to demand.
- **Dispatched Deduction**: Dispatched or delivered shipment items (`SalesShipmentStatus.Dispatched` or `Delivered`) against the order lines are deducted:
  $$\text{OutstandingDemand} = \max(0, \text{ConfirmedSalesOrderQuantity} - \text{DispatchedQuantity})$$
- **Simplified Shortage Formula**:
  $$\text{ShortageQuantity} = \max(0, \text{OutstandingDemand} - \text{TotalOnHand})$$
  - Uses total physical on-hand stock from the selected warehouse (`QuantityOnHand`).
  - Does NOT calculate or deduct expired stock separately (`ExpiredQuantity = 0`).
  - Ignores allocated, reserved, and quarantine quantities (`QuantityAllocated = 0`, `QuantityQuarantine = 0`).
  - Does NOT calculate or include pending PO or GRN quantities (`QuantityOnOrder = 0`).
  - Does NOT introduce UOM conversion (assumes matching base UOM).
  - Sets $\text{NetAvailableStock} = \text{TotalOnHand}$.
- **Pending PR Handling & Additional PR Calculation**:
  - `PendingPrQuantity` represents active, non-cancelled Purchase Requisitions (`PurchaseRequisitionStatus.Draft`, `Submitted`, `Approved`) linked to the assessed Sales Order.
  - Cancelled PRs (`PurchaseRequisitionStatus.Cancelled`) are strictly excluded.
  - `PendingPrQuantity` is displayed separately and does NOT reduce `ShortageQuantity`.
  - `AdditionalPrRequiredQuantity` is calculated as:
    $$\text{AdditionalPrRequiredQuantity} = \max(0, \text{ShortageQuantity} - \text{PendingPrQuantity})$$
  - When creating a new Draft PR for Sales Order replenishment, `AdditionalPrRequiredQuantity` is used for line sizing. If `AdditionalPrRequiredQuantity == 0`, no duplicate PR is created.
- **Trigger**: Replenishment is triggered whenever `ShortageQuantity > 0`.
- **Targeting**: Evaluates a specific Sales Order via `request.SalesOrderId`, or all active Confirmed Sales Orders in scope.

##### Calculation & Draft PR Sizing Examples

| Confirmed SO Qty | Dispatched Qty | Total On-Hand | Shortage | Pending PR Qty | Additional PR Required | Action / PR Created Qty |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| 500 | 0 | 100 | **400** | 0 | **400** | Create Draft PR for 400 |
| 500 | 0 | 100 | **400** | 200 | **200** | Create Draft PR for 200 |
| 500 | 0 | 100 | **400** | 400 | **0** | Do not create another PR (0 items) |
| 500 | 0 | 100 | **400** | 500 | **0** | Do not create another PR (0 items) |
| 500 | 0 | 100 | **400** | 400 (Cancelled) | **400** | Create Draft PR for 400 (Cancelled excluded) |
| 100 | 20 | 30 | **50** | 0 | **50** | Create Draft PR for 50 |

#### Method 2 — Reorder Level (`ReorderLevel`)
Evaluates warehouse-specific or product default planning settings to trigger replenishment when stock drops to or below the reorder threshold.
- **Trigger Condition**:
  $$\text{IsTriggered} = \text{StockPosition} \le \text{ReorderLevel}$$
- **Sizing Policy**:
  - Reorder Level is a **trigger**, not automatically the purchase quantity.
  - When triggered:
    - If $\text{MaxStockQuantity} > 0$: $\text{ReplenishQty} = \max(\text{MaxStockQuantity} - \text{StockPosition}, \text{ReorderQuantity})$.
    - Else if $\text{ReorderQuantity} > 0$: $\text{ReplenishQty} = \text{ReorderQuantity}$.
    - Else: $\text{ReplenishQty} = \max(0, \text{ReorderLevel} - \text{StockPosition})$.
  - When NOT triggered ($\text{StockPosition} > \text{ReorderLevel}$):
    $$\text{ReplenishQty} = 0, \quad \text{HasShortage} = \text{false}$$
- **Formula**:
  $$\text{ShortageQuantity} = \text{ReplenishQty}$$

#### Method 3 — Minimum Stock Level (`MinimumStock`)
Identifies stock positions that have fallen below the configured minimum stock level and calculates the deficit required to restore the minimum level.
- **Trigger Condition**:
  $$\text{IsTriggered} = (\text{MinStockQuantity} > 0) \land (\text{StockPosition} < \text{MinStockQuantity})$$
- **Deficit Formula**:
  $$\text{ShortageQuantity} = \begin{cases} \max(0, \text{MinStockQuantity} - \text{StockPosition}) & \text{if } \text{IsTriggered} \\ 0 & \text{otherwise} \end{cases}$$
- **Required Quantity**: Recorded as `MinStockQuantity`.

#### Method 4 — Maximum Stock Level (`MaximumStock`)
Calculates the quantity required to replenish the stock position back to the configured maximum stock capacity.
- **Trigger Condition**:
  $$\text{IsTriggered} = (\text{MaxStockQuantity} > 0) \land (\text{StockPosition} < \text{MaxStockQuantity})$$
- **Replenish Formula**:
  $$\text{ShortageQuantity} = \begin{cases} \max(0, \text{MaxStockQuantity} - \text{StockPosition}) & \text{if } \text{IsTriggered} \\ 0 & \text{otherwise} \end{cases}$$
- **Required Quantity**: Recorded as `MaxStockQuantity`.
- **Configuration Validation**: If $\text{MinStockQuantity} > \text{MaxStockQuantity}$, the engine populates `WarningMessage` on the line: `Inconsistent planning configuration: MinStockQuantity is greater than MaxStockQuantity`.

#### Default / Manual Assessment (`Manual`)
Evaluates explicit required quantities provided in `request.Items`:
$$\text{ShortageQuantity} = \max(0, \text{RequiredQuantity} - \text{NetAvailableStock})$$

---

## 4. Draft Purchase Requisition Creation Lifecycle & Invariants

When shortages or replenishment needs are confirmed by an authorized user, the engine generates a genuine persistent Draft Purchase Requisition by delegating to `IPurchaseRequisitionService.CreateRequisitionAsync`.

### Invariants:
1. **Status is Strictly Draft**: The created requisition has `PurchaseRequisitionStatus.Draft`.
2. **No Automatic Approval**: The document is never automatically approved. It must traverse the standard procurement approval workflow (`IApprovalWorkflowService`).
3. **No Automatic Purchase Order**: No `PurchaseOrder` or supplier contract is generated.
4. **No Stock Deductions or Allocations**: Zero inventory balances are modified, zero stock is allocated, and zero stock movements (`InventoryTransaction`) are posted.
5. **Traceable Source Document**: The source entity and type (`SalesShipment`, `SalesOrder`, `InventoryPlanning`, or `Manual`) are recorded in the requisition notes and headers.
6. **Line Item Fidelity**: Every item captures `ProductId`, `Quantity`, `UnitOfMeasureId`, `EstimatedUnitPrice`, and `Remarks`.

---

## 4.1 Durable Idempotency, Concurrency, and Deduplication Architecture

To protect against duplicate purchase requisitions arising from network retries, double-clicks, or concurrent user submissions, the engine implements a multi-tier idempotency and atomic deduplication mechanism:

### 1. Client-Supplied Idempotency Key
- The API accepts an optional `IdempotencyKey` property in `CreateReplenishmentPrRequest` or via the standard HTTP request header `X-Idempotency-Key`.
- When supplied, this key uniquely identifies the replenishment attempt.

### 2. Multi-Scope Source Document Validation
- When `SourceType` is `SalesOrder` or `SalesShipment` and a `SourceEntityId` is provided, the engine queries `SalesOrders` to verify that the source document exists, is active, and strictly belongs to the authorized `(TenantId, CompanyId)`.
- Cross-company source manipulation is rejected with `InvalidOperationException`.

### 3. Active Draft PR Detection & Safe Replay
- The engine formats structured tags in `Notes`: `[IdempotencyKey:{key}]` and `[Source:{type}:{id}]`.
- Prior to creating a requisition, it queries `PurchaseRequisitions` within the same `(TenantId, CompanyId)` where `Status != Cancelled`.
- If an existing active PR matches the idempotency key or source entity, the engine aborts duplicate creation and returns the existing requisition result with `IsReused = true`.

### 4. Atomic Database-Level Concurrency Protection
- To guard against simultaneous race conditions, the engine derives a deterministic `RequisitionNumber`:
  - From `IdempotencyKey`: `$"PR-IDEM-{SHA256(key)[..12]}"`
  - From `SourceEntityId`: `$"PR-REPL-{sourceShortId}-A{attempt}"`
- The database enforces uniqueness via the pre-existing unique index:
  ```
  IX_PurchaseRequisitions_TenantId_CompanyId_RequisitionNumber (TenantId, CompanyId, RequisitionNumber)
  ```
- If two parallel requests race, one succeeds at the storage layer while the second encounters a unique constraint violation in `PurchaseRequisitionService`. The replenishment engine intercepts the constraint collision, queries the winning requisition, and safely returns it to the second caller with `IsReused = true`.
- This mechanism is 100% atomic and introduces **zero schema migrations**.

### 5. Cancelled PR Recovery Lifecycle
- A cancelled purchase requisition does **not** permanently lock or block a subsequent replenishment request.
- The active PR lookup filters out `PurchaseRequisitionStatus.Cancelled`.
- When an operation is retried following a cancellation, the attempt counter increments (e.g. `PR-IDEM-...-A2`), generating a distinct requisition number that avoids collision with historical cancelled records.

---

## 4.2 Existing Draft PR Visibility, Progress Indicators, Error Handling, and Navigation (Phase 2)

Phase 2 enhances the user and system lifecycle by exposing active Draft PR status, safe retry semantics, clear progress indicators, and dedicated inventory navigation:

### 1. Existing Draft PR Visibility in Dispatch & Orders
- **Availability Query Enrichment**: `ISalesShipmentService.GetOrderDispatchAvailabilityAsync` inspects `PurchaseRequisitions` in the same `(TenantId, CompanyId)` where `Status != Cancelled` matching the sales order reference tags.
- **DTO Metadata**:
  - `SalesOrderDispatchAvailabilityDto`: surfaces `HasPendingPurchaseRequisitions` (boolean) and `TotalPendingPurchaseRequisitions` (integer count).
  - `SalesOrderDispatchLineAvailabilityDto`: surfaces `HasPendingPurchaseRequisition` (boolean), `PendingPurchaseRequisitionId` (Guid?), `PendingPurchaseRequisitionNumber` (string?), and `PendingPurchaseRequisitionStatus` (string?).
- **User Interface State**:
  - Shortage analysis displays an informative pending banner when open requisitions exist for the order.
  - Line items display a distinct `PR Pending: {number}` warning badge, disable the redundant `Requisition Stock` button, and present an `Inspect PR` button navigating directly to `/app/procurement/purchase-requisitions/{id}`.
- **Strict Accounting Invariant**: Unapproved Draft PRs NEVER decrement shortage quantities or increment available stock. Shortage quantities remain truthful until actual Purchase Orders are approved, received, and posted.
- **Cancelled PR Recovery**: When a requisition is cancelled, subsequent calls to `GetOrderDispatchAvailabilityAsync` automatically clear the pending status, allowing authorized users to generate fresh replenishment requests without permanent lockouts.

### 2. Indeterminate Progress Feedback
- **Measured Progress**: Stock assessment and batch submission display indeterminate progress bars (`.erp-progress-bar-indeterminate`) accompanied by informative status messages.
- **No Fabricated Metrics**: Percentage completion is never arbitrarily faked or simulated client-side.
- **Duplicate Click Prevention**: Action buttons (`Assess Stock`, `Create Draft PR`, modal submission) are disabled while asynchronous operations are in-flight.

### 3. Error Handling, Input Preservation, and Safe Retry
- **Categorized Errors**: Failures are translated into user-friendly error categories (`Validation`, `Authorization`, `Network`, `Conflict`, `Server`) with actionable remediation guidance.
- **State Preservation**: On transient network failures, user selections, checkbox states, and edited replenishment quantities are strictly preserved in client memory.
- **Client Idempotency Key Retention**: The client-generated `idempotencyKey` is retained across retry attempts (`retrySubmission()`), guaranteeing that network retries safely replay against the backend atomic deduplication mechanism without creating duplicate documents.

### 4. Dedicated Inventory Navigation & Standalone Batch Replenishment
- **Route**: Dedicated route `/app/inventory/replenishment`, guarded by `permissionGuard(['INVENTORY.VIEW'])`.
- **Navigation Shell**: Integrated under Inventory navigation in `tenant-layout.component.ts` with label `Stock Replenishment` (`pi pi-sync`) visible to `Inventory Manager`, `Inventory Officer`, and `Tenant Administrator`.
- **Overview Stage**: Added `Stock Replenishment` step in `inventory-overview.component.ts` process flow.
- **Batch Processing Workflow**:
  1. Select target warehouse facility.
  2. Execute multi-item shortage assessment.
  3. Interactive grid displaying net availability, allocations, and shortages with selectable line checkboxes.
  4. Batch confirmation modal summarizing line count and estimated requisition spend.
  5. Single atomic Draft PR generation containing all selected lines with zero inventory movement.

---

## 5. Security and Access-Control Policy

### 5.1 Exact Role-Permission Matrix

The inventory replenishment engine enforces the following exact access-control matrix across all endpoints and clients:

| Role | View Screen / Data | Run Assessment (`POST /assess`) | Create Draft PR (`POST /draft-purchase-requisition`) |
| :--- | :--- | :--- | :--- |
| **Inventory Manager** | Yes | Yes | Yes |
| **Inventory Staff / Officer** | Yes | Yes | Yes |
| **Tenant Administrator** | Yes | Yes | Yes |
| **Sales Staff** | Yes | No (403 Forbidden) | No (403 Forbidden) |
| **Sales Manager** | Yes | No (403 Forbidden) | No (403 Forbidden) |
| **Procurement Manager** | Yes (View only) | No (403 Forbidden) | No (403 Forbidden) |
| **Procurement Officer** | Yes (View only) | No (403 Forbidden) | No (403 Forbidden) |
| **Other Users with `INVENTORY.VIEW`** | Yes | No (403 Forbidden) | No (403 Forbidden) |
| **Users without `INVENTORY.VIEW`** | No (403 Forbidden) | No (403 Forbidden) | No (403 Forbidden) |

*Important Policy Rule*: Replenishment execution permissions (`INVENTORY.REPLENISH.CREATE`) are **not** granted to Procurement roles. Procurement roles have view-only access to replenishment shortage data and manage requisitions once submitted into the procurement lifecycle.

### 5.2 Permission Separation & Catalogue

Defined in `Security.Bootstrap.Permissions.PermissionCatalogue`:
- **`INVENTORY.VIEW`**: Grants read-only visibility into replenishment screens, stock positions, and existing assessments.
- **`INVENTORY.REPLENISH.CREATE`**: Authoritative execution permission required to run stock shortage assessments and generate Draft Purchase Requisitions.

### 5.3 Backend Enforcement (Mandatory Security Boundary)
Both replenishment endpoints on `ReplenishmentController` are protected with `[RequirePermission("INVENTORY.REPLENISH.CREATE")]`:
1. `POST /assess`: Protected with `INVENTORY.REPLENISH.CREATE`. Direct API calls by viewers (e.g., Sales Staff, Sales Managers, Procurement Officers) return `403 Forbidden`.
2. `POST /draft-purchase-requisition`: Protected with `INVENTORY.REPLENISH.CREATE`. Direct API calls without this permission return `403 Forbidden`.
3. Organizational scope (`TenantId`, `CompanyId`, `BranchId`) is independently validated via `ValidateScopeAccess(companyId, branchId)` and warehouse company matching.

### 5.4 Frontend Enforcement
- In `inventory-replenishment.component.ts`:
  - `canRunAssessment`: Computed signal requiring `INVENTORY.REPLENISH.CREATE` (or platform/tenant admin).
  - `canCreatePr`: Computed signal requiring `INVENTORY.REPLENISH.CREATE` (or platform/tenant admin).
  - Client actions guard: `runAssessment()` and `openConfirmDialog()` verify permissions and set an informative error banner if a view-only user attempts execution.
- In `inventory-replenishment.component.html`:
  - `Re-Assess` action button is guarded with `@if (canRunAssessment())`.
  - Filter card action renders disabled with label `Assess Shortages (View Only)` for view-only users.

---

## 6. API and Integration Contracts

### Controller: `API.Features.Domain.ReplenishmentController`
Route: `api/companies/{companyId:guid}/branches/{branchId:guid}/inventory/replenishment`

#### Endpoint 1: Stock Shortage Assessment
- **Method**: `POST /assess`
- **Permission**: `[RequirePermission("INVENTORY.REPLENISH.CREATE")]`
- **Request Body (`ReplenishmentAssessmentRequest`)**:
  ```json
  {
    "warehouseId": "9a9a9a9a-9a9a-9a9a-9a9a-9a9a9a9a9a9a",
    "asOfDate": "2026-11-27T00:00:00Z",
    "method": 1,
    "salesOrderId": "77777777-7777-7777-7777-777777777777",
    "items": []
  }
  ```
  *Note*: `method` accepts `0` (Manual), `1` (ConfirmedSalesOrder), `2` (ReorderLevel), `3` (MinimumStock), or `4` (MaximumStock).
- **Response**: `ApiResponse<ReplenishmentAssessmentResult>` containing:
  - `warehouseId`, `warehouseCode`, `warehouseName`, `companyId`, `branchId`, `tenantId`, `assessedAt`, `method`
  - `totalLinesAssessed`, `linesWithShortage`, `hasAnyShortage`
  - `lines`: Array of `ReplenishmentLineAssessmentDto` with complete breakdown:
    - `requiredQuantity`, `quantityOnHand`, `expiredQuantity`, `eligibleOnHandQuantity`
    - `quantityAllocated`, `quantityQuarantine`, `uncommittedStockQuantity`
    - `quantityOnOrder`, `netAvailableStock`, `stockPosition`
    - `shortageQuantity`, `hasShortage`, `isTriggered`
    - `reorderLevel`, `reorderQuantity`, `minStockLevel`, `maxStockLevel`
    - `calculationDetails`, `warningMessage`
    - `unitOfMeasureId`, `unitOfMeasure`, `estimatedUnitPrice`

#### Endpoint 2: Draft Purchase Requisition Creation
- **Method**: `POST /draft-purchase-requisition`
- **Permission**: `[RequirePermission("INVENTORY.REPLENISH.CREATE")]`
- **Request Body (`CreateReplenishmentPrRequest`)**:
  ```json
  {
    "warehouseId": "9a9a9a9a-9a9a-9a9a-9a9a-9a9a9a9a9a9a",
    "sourceType": 1,
    "sourceEntityId": "77777777-7777-7777-7777-777777777777",
    "sourceReference": "SO-2026-0001",
    "idempotencyKey": "IDEM-SO-2026-0001",
    "requiredDate": "2026-12-05T00:00:00Z",
    "notes": "Confirmed Sales Order SO-2026-0001 replenishment requisition.",
    "items": [
      {
        "productId": "44444444-4444-4444-4444-444444444444",
        "requestedQuantity": 35.0,
        "unitOfMeasureId": "33333333-3333-3333-3333-333333333333",
        "estimatedUnitPrice": 150.0,
        "remarks": "Replenishment for SO-2026-0001"
      }
    ]
  }
  ```
- **Response**: `ApiResponse<DraftPurchaseRequisitionResult>`
  ```json
  {
    "succeeded": true,
    "data": {
      "requisitionId": "f1f1f1f1-f1f1-f1f1-f1f1-f1f1f1f1f1f1",
      "requisitionNumber": "PR-20261127-001",
      "status": "Draft",
      "itemCount": 1,
      "totalAmount": 5250.00,
      "isReused": false,
      "message": "Draft Purchase Requisition 'PR-20261127-001' created successfully for 1 item(s). Zero stock deducted or allocated."
    }
  }
  ```

---

## 7. Approved Two-List Enhancement: Replenishments to Run & Completed Replenishments

To provide visibility into outstanding replenishment demand and operational traceability, the Inventory Replenishment screen is enhanced with two primary lists modeled directly after the **Sales Order Register** (`sales-order-register.component.ts / .html`).

### 7.1 List 1 — Replenishments to Run (Outstanding Requirements)

#### Purpose & Discovery Rules
Displays pending replenishment requirements awaiting execution across the active company and branch scope:
1. **Confirmed Sales Order Demand (Method 1)**: Discovers Confirmed Sales Orders (`Status == Confirmed`) where line items have outstanding unfulfilled demand (`QuantityOrdered > QuantityDispatched`).
2. **Reorder Level Trigger Scans (Method 2)**: Discovers warehouse-specific inventory policies where the stock position is at or below the configured reorder level.
3. **Minimum Stock Deficit Scans (Method 3)**: Discovers warehouse positions below the configured minimum safety stock level.
4. **Maximum Stock Restoration Scans (Method 4)**: Discovers warehouse positions configured for periodic maximum stock replenishment.

#### Table Configuration & Interaction Pattern
- **Component**: Reuses shared `AppDataTableComponent` with `DataTableColumn<ReplenishmentRequirementDto>`.
- **Search & Filter Controls**:
  - Quick Search: Searches by requirement reference, warehouse, or product keywords.
  - Filter Pills: `All Methods`, `Confirmed Sales Orders`, `Reorder Level`, `Minimum Stock`, `Maximum Stock`.
- **Columns**:
  - `requirementReference`: Requirement reference (e.g. Sales Order number `SO-202611-0012` or planning scan identifier `WH-REORDER-01`).
  - `warehouseName`: Target warehouse facility name and code (`RETAIL-WH1`).
  - `assessmentMethod`: Method badge (`Confirmed Sales Order`, `Reorder Level`, `Minimum Stock`, `Maximum Stock`).
  - `productSummary`: Text summary of demand (e.g., `3 item(s) pending fulfillment` or `Catalog replenishment scan`).
  - `targetDate`: Target / requirement date (formatted via locale).
  - `status`: Status badge (`Pending Assessment`, `Shortage Identified`).
- **Actions**:
  - `Run Replenishment` (primary action, guarded by `canRunAssessment()` / `INVENTORY.REPLENISH.CREATE`). Launches the replenishment assessment and opens the interactive line shortage review grid to create a Draft PR.

### 7.2 List 2 — Completed Replenishments (Execution History)

#### Purpose & Audit Invariants
- Displays actual historical replenishment execution records only. Never displays unexecuted requirements as completed runs.
- **Execution Invariants**:
  - Every assessment execution and re-execution creates a new, immutable history entry. Previous runs are never overwritten.
  - Assessment success and Draft PR creation success are tracked and recorded independently.
  - Successful assessments where no shortage exists (adequate stock) are recorded with zero PR created.
  - Failed assessments and failed Draft PR creation attempts are recorded with their explicit error/failure reasons.
  - Links to the generated Draft Purchase Requisition in the Procurement module when a PR exists.

#### Table Configuration & Interaction Pattern
- **Component**: Reuses shared `AppDataTableComponent` with `DataTableColumn<ReplenishmentExecutionHistoryDto>`.
- **Search & Filter Controls**:
  - Quick Search: Searches by run reference (`REP-YYYYMMDD-XXXX`), warehouse, PR number, or executing user.
  - Filter Pills: `All Runs`, `PR Created`, `Stock Adequate`, `Failed`.
- **Columns**:
  - `runReference`: Execution reference (e.g., `REP-20261129-0001`).
  - `executedAt`: Date & time of execution.
  - `executedByUserName`: Name of user who ran the assessment / created the PR.
  - `assessmentMethod`: Method badge (`Confirmed Sales Order`, `Reorder Level`, `Min Stock`, `Max Stock`).
  - `warehouseName`: Facility name and code.
  - `assessmentOutcome`: Badge (`Shortage Detected`, `Stock Adequate`, `Failed`).
  - `linesSummary`: Assessed lines count and shortage count (e.g., `15 lines (4 shortages)`).
  - `draftPrOutcome`: Status badge (`PR Created`, `No PR Needed`, `Skipped`, `Failed`).
  - `purchaseRequisitionNumber`: Requisition identifier linked when present (`PR-202611-0001`).
  - `comments`: Comments or failure reason.
- **Actions**:
  - `View Details`: Opens execution detail inspection modal showing complete line-by-line metrics.
  - `Inspect PR`: Directly navigates to the generated Draft PR in Procurement (`/app/procurement/purchase-requisitions`).

### 7.3 Audit Persistence via DomainAuditRecord (Zero-Migration)

To guarantee zero database schema migration risk and conform to the project's non-breaking migration policy, execution history is persisted using the existing `DomainAuditRecord` table in `DomainDbContext`:
- `EntityName`: `"InventoryReplenishmentRun"`
- `EntityId`: `RunId.ToString()`
- `Action`: `"ReplenishmentAssessment"` or `"DraftPrCreation"`
- `TenantId`: Scope-enforced `authResult.TenantId`
- `UserId`: Actor user identity
- `Timestamp`: UTC timestamp of the execution event
- `NewValues`: Versioned JSON serialization of `ReplenishmentExecutionHistoryDetailDto`, containing:
  - Header data (run reference, warehouse, method, outcome, user, timestamps, PR details)
  - Line-level calculation snapshots (physical on-hand, expired, allocated, quarantine, PO supply, net available, shortages, unit prices, totals)

### 7.4 New API Read Endpoints

All endpoints are hosted on `ReplenishmentController` and protected with `[RequirePermission("INVENTORY.VIEW")]`:
1. `GET /api/companies/{companyId}/branches/{branchId}/inventory/replenishment/requirements`:
   Returns list of `ReplenishmentRequirementDto`.
2. `GET /api/companies/{companyId}/branches/{branchId}/inventory/replenishment/history`:
   Returns list of `ReplenishmentExecutionHistoryDto`.
3. `GET /api/companies/{companyId}/branches/{branchId}/inventory/replenishment/history/{runId:guid}`:
   Returns single `ReplenishmentExecutionHistoryDetailDto` for the "View Details" inspection modal.

---

## 8. Extensibility Provisions for Future Scenarios

The shared replenishment engine is explicitly architected to support future scenarios without requiring schema changes or duplicate engines:

### Scenario A — Sales Order Confirmed Shortage Assessment
- **Workflow**: Automated or on-demand demand calculation directly from Confirmed Sales Orders.
- **Implementation**: Uses `ReplenishmentAssessmentMethod.ConfirmedSalesOrder` with `ReplenishmentSourceType.SalesOrder`. Evaluates unfulfilled demand against net stock and sizes Draft PR lines.

### Scenario B — Reorder Level & Min/Max Inventory Planning
- **Workflow**: Automated or periodic warehouse planning scans.
- **Implementation**: Uses `ReplenishmentAssessmentMethod.ReorderLevel`, `MinimumStock`, or `MaximumStock` with `ReplenishmentSourceType.InventoryPlanning`. Employs effective warehouse overrides and product defaults.

### Scenario C — Sales Dispatch Shortages
- **Status**: Implemented and live via `SalesShipmentService` delegating to `IInventoryReplenishmentEngine`.

---

## 9. Automated Test Verification Summary

All 28 automated integration and security tests in `InventoryReplenishmentEngineTests.cs` pass:

- [x] `StockAssessment_AccuratelyCalculatesShortage_ExcludingQuarantineAndExpired`
- [x] `CrossCompanyOpenPoSupply_IsStrictlyIsolated_AndDoesNotCrossCompanyBoundaries`
- [x] `CreateDraftPurchaseRequisition_CreatesPersistentDraftPr_WithoutStockDeduction`
- [x] `Security_MissingReplenishPermission_ReturnsForbidden`
- [x] `Security_WithReplenishPermission_ReturnsSuccess`
- [x] `Security_CrossCompanyAccess_IsForbidden`
- [x] `Security_AssessEndpoint_RequiresReplenishCreatePermission`
- [x] `Security_RolePermissionMatrix_EnforcesStrictAccessPolicy` (9 test cases covering all roles: Inventory Manager, Inventory Staff, Tenant Admin, Sales Staff, Sales Manager, Procurement Manager, Procurement Officer, Viewer, No Access)
- [x] `Assessment_Method1_ConfirmedSalesOrder_ShortageCalculatedCorrectly`
- [x] `Assessment_Method2_ReorderLevel_TriggersAtOrBelowThreshold_AndSizesReplenishment`
- [x] `Assessment_Method3_MinimumStock_CalculatesDeficitToRestoreMinimum`
- [x] `Assessment_Method4_MaximumStock_CalculatesQuantityToReachMaximum_AndWarnsOnInconsistentSettings`
- [x] `CreateDraftPurchaseRequisition_AtomicBatchWithMultipleLines_CreatesSingleDraftPr`
- [x] `Idempotency_SameKeyReplay_ReturnsExistingActiveDraftPrWithoutDuplicate`
- [x] `Idempotency_ConcurrentRequests_AtomicConstraintPreventsDuplicate`
- [x] `Idempotency_CancelledPr_AllowsNewDraftReplenishment`
- [x] `SalesShipment_GetOrderDispatchAvailability_ReflectsPendingDraftPr_AndExcludesCancelledPr`
- [x] `TwoList_GetPendingRequirementsAsync_ReturnsSalesOrdersAndFacilityPlanningTriggers`
- [x] `TwoList_AssessStockAsync_RecordsAuditRecord_AccessibleViaHistoryAndDetail`
- [x] `TwoList_Endpoints_RequirementsAndHistory_RequireInventoryView`

---

## 10. Role Template Synchronization & Development Database Resolution

### Root Cause Analysis of Access Denied / View Only on Development Databases
When `INVENTORY.REPLENISH.CREATE` was introduced into `StandardRoleTemplates.cs` for `Tenant Admin`, `Inventory Manager`, and `Inventory Officer`, `StandardRoleTemplates.CurrentVersion` remained at version `9`.

In ApexERP's RBAC lifecycle, `SecurityBootstrapService.UpgradeExistingTenantsAsync()` synchronizes newly added permissions to existing tenants only when `existingRole.TemplateVersion < template.Version`. Because existing roles in the development database were already stamped at version `9`, `UpgradeExistingTenantsAsync()` skipped updating their role permissions on server startup.

Consequently:
1. `novaadmin@nova.lk` (Tenant Admin): Attempting to run assessment received `403 Forbidden` (`INVENTORY.REPLENISH.CREATE` missing).
2. `novaretainvstf@novareta.local` (Inventory Officer): Button rendered as `Assess Shortages (View Only)` because their JWT claim lacked `INVENTORY.REPLENISH.CREATE`.

### Correction Applied
- Incremented `StandardRoleTemplates.CurrentVersion` from `9` to `10`.
- On next application startup or bootstrap run, `UpgradeExistingTenantsAsync()` evaluates `existingRole.TemplateVersion (9) < template.Version (10) == true`, which:
  1. Additively synchronizes `INVENTORY.REPLENISH.CREATE` into existing tenant roles (`Tenant Admin`, `Inventory Manager`, `Inventory Officer`).
  2. Updates `existingRole.TemplateVersion` to `10`.
  3. Leaves user-customized roles intact without dropping any custom permissions.
  4. Deliberately excludes Sales Staff, Sales Manager, Procurement Manager, and Procurement Officer from `INVENTORY.REPLENISH.CREATE`, strictly preserving the required least-privilege matrix.
