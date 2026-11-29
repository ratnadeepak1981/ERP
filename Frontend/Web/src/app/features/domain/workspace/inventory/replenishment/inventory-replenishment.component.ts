import {
  Component,
  OnInit,
  OnDestroy,
  inject,
  signal,
  computed,
  ChangeDetectionStrategy
} from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule, ReactiveFormsModule, FormBuilder, Validators } from '@angular/forms';
import { Router, RouterModule } from '@angular/router';
import { Subscription } from 'rxjs';
import { ButtonModule } from 'primeng/button';
import { InputTextModule } from 'primeng/inputtext';
import { DialogModule } from 'primeng/dialog';
import { CheckboxModule } from 'primeng/checkbox';
import { AppPageHeaderComponent } from '../../../../../shared/components/page-header/page-header.component';
import { AppDataTableComponent } from '../../../../../shared/components/data-table/data-table.component';
import { AppLoadingStateComponent } from '../../../../../shared/components/loading-state/loading-state.component';
import { AppErrorStateComponent } from '../../../../../shared/components/error-state/error-state.component';
import { AppEmptyStateComponent } from '../../../../../shared/components/empty-state/empty-state.component';
import { AccessDeniedComponent } from '../../../../../shared/components/access-denied/access-denied.component';
import { InventoryService } from '../../../../../core/services/inventory.service';
import { MasterDataService } from '../../../../../core/services/master-data.service';
import { WorkspaceScopeService } from '../../../../../core/services/workspace-scope.service';
import { AuthService } from '../../../../../core/auth/auth.service';
import {
  ReplenishmentAssessmentRequest,
  ReplenishmentAssessmentResult,
  ReplenishmentLineAssessmentDto,
  CreateReplenishmentPrRequest,
  DraftPurchaseRequisitionResult,
  ReplenishmentSourceType,
  ReplenishmentAssessmentMethod,
  ReplenishmentRequirementDto,
  ReplenishmentExecutionHistoryDto,
  ReplenishmentExecutionHistoryDetailDto
} from '../../../../../core/models/inventory.models';
import { WarehouseItem } from '../../../../../core/models/scope.models';
import { DataTableColumn, DataTableAction } from '../../../../../shared/models/data-table-config.model';

export interface ReplenishmentLineRow extends ReplenishmentLineAssessmentDto {
  selected: boolean;
  orderQuantity: number;
  lineTotal: number;
  hasValidationError?: boolean;
  validationMessage?: string;
}

export interface ReplenishmentErrorInfo {
  category: 'Validation' | 'Authorization' | 'Network' | 'Conflict' | 'Server';
  title: string;
  message: string;
  suggestedAction: string;
  canRetry: boolean;
  affectedItem?: string;
}

export type ReplenishmentTab = 'to-run' | 'completed' | 'assess';
export type RequirementFilter = 'all' | 'sales-order' | 'reorder-level' | 'min-stock' | 'max-stock';
export type HistoryFilter = 'all' | 'pr-created' | 'no-pr' | 'failed';

@Component({
  selector: 'app-inventory-replenishment',
  standalone: true,
  imports: [
    CommonModule,
    FormsModule,
    ReactiveFormsModule,
    RouterModule,
    ButtonModule,
    InputTextModule,
    DialogModule,
    CheckboxModule,
    AppPageHeaderComponent,
    AppDataTableComponent,
    AppLoadingStateComponent,
    AppEmptyStateComponent,
    AccessDeniedComponent
  ],
  templateUrl: './inventory-replenishment.component.html',
  styleUrl: './inventory-replenishment.component.scss',
  changeDetection: ChangeDetectionStrategy.OnPush
})
export class InventoryReplenishmentComponent implements OnInit, OnDestroy {
  readonly inventoryService = inject(InventoryService);
  readonly masterDataService = inject(MasterDataService);
  readonly scopeService = inject(WorkspaceScopeService);
  readonly authService = inject(AuthService);
  readonly router = inject(Router);
  private readonly fb = inject(FormBuilder);
  private readonly subs = new Subscription();

  // Tab & Navigation State
  readonly activeTab = signal<ReplenishmentTab>('to-run');

  // Breadcrumbs
  readonly breadcrumbs = [
    { label: 'Workspace', routerLink: '/app/dashboard' },
    { label: 'Inventory', routerLink: '/app/inventory' },
    { label: 'Stock Replenishment' }
  ];

  // List 1: Replenishments to Run
  readonly requirements = signal<ReplenishmentRequirementDto[]>([]);
  readonly requirementsLoading = signal<boolean>(false);
  readonly searchRequirementTerm = signal<string>('');
  readonly activeRequirementFilter = signal<RequirementFilter>('all');

  // List 2: Completed Replenishments
  readonly executionHistory = signal<ReplenishmentExecutionHistoryDto[]>([]);
  readonly historyLoading = signal<boolean>(false);
  readonly searchHistoryTerm = signal<string>('');
  readonly activeHistoryFilter = signal<HistoryFilter>('all');

  // Execution History Detail Modal
  readonly historyDetailDialogVisible = signal<boolean>(false);
  readonly selectedHistoryDetail = signal<ReplenishmentExecutionHistoryDetailDto | null>(null);
  readonly historyDetailLoading = signal<boolean>(false);

  // Assessment & PR Creation State (Tab 3 / Action)
  readonly isAssessing = signal<boolean>(false);
  readonly isSubmitting = signal<boolean>(false);
  readonly error = signal<ReplenishmentErrorInfo | null>(null);
  readonly warehouses = signal<WarehouseItem[]>([]);
  readonly selectedWarehouseId = signal<string>('');
  readonly assessmentResult = signal<ReplenishmentAssessmentResult | null>(null);
  readonly lineRows = signal<ReplenishmentLineRow[]>([]);
  readonly createdRequisition = signal<DraftPurchaseRequisitionResult | null>(null);
  readonly confirmDialogVisible = signal<boolean>(false);

  // Durable Idempotency Tracking: preserved across retries
  readonly currentIdempotencyKey = signal<string>('');

  // Confirmation Form
  readonly confirmForm = this.fb.group({
    requiredDate: [
      new Date(Date.now() + 7 * 86400000).toISOString().substring(0, 10),
      Validators.required
    ],
    notes: ['Batch Inventory Replenishment Requisition']
  });

  // Authorization & Permissions
  readonly hasPermission = computed(() => {
    if (this.authService.isTenantAdmin() || this.authService.isPlatformAdmin()) return true;
    const perms = this.authService.permissions();
    return perms.includes('INVENTORY.VIEW') || perms.includes('INVENTORY.REPLENISH.CREATE');
  });

  readonly canRunAssessment = computed(() => {
    if (this.authService.isTenantAdmin() || this.authService.isPlatformAdmin()) return true;
    const perms = this.authService.permissions();
    return perms.includes('INVENTORY.REPLENISH.CREATE');
  });

  readonly canCreatePr = computed(() => {
    if (this.authService.isTenantAdmin() || this.authService.isPlatformAdmin()) return true;
    const perms = this.authService.permissions();
    return perms.includes('INVENTORY.REPLENISH.CREATE');
  });

  // Computeds for Assessment & PR Creation
  readonly selectedLines = computed(() => this.lineRows().filter(l => l.selected));
  readonly selectedLinesCount = computed(() => this.selectedLines().length);

  readonly totalSelectedQuantity = computed(() =>
    this.selectedLines().reduce((sum, l) => sum + (l.orderQuantity || 0), 0)
  );

  readonly totalEstimatedSpend = computed(() =>
    this.selectedLines().reduce((sum, l) => sum + (l.lineTotal || 0), 0)
  );

  readonly warehouseOptions = computed(() =>
    this.warehouses().map(w => ({
      label: `${w.warehouseName} (${w.warehouseCode})`,
      value: w.warehouseId
    }))
  );

  readonly isAllSelected = computed(() => {
    const rows = this.lineRows();
    return rows.length > 0 && rows.every(r => r.selected);
  });

  // Filtered Requirements Computed (List 1)
  readonly filteredRequirements = computed<ReplenishmentRequirementDto[]>(() => {
    let list = [...this.requirements()];
    const filter = this.activeRequirementFilter();

    if (filter !== 'all') {
      list = list.filter(r => {
        if (filter === 'sales-order') return r.assessmentMethod === ReplenishmentAssessmentMethod.ConfirmedSalesOrder;
        if (filter === 'reorder-level') return r.assessmentMethod === ReplenishmentAssessmentMethod.ReorderLevel;
        if (filter === 'min-stock') return r.assessmentMethod === ReplenishmentAssessmentMethod.MinimumStock;
        if (filter === 'max-stock') return r.assessmentMethod === ReplenishmentAssessmentMethod.MaximumStock;
        return true;
      });
    }

    const term = this.searchRequirementTerm().trim().toLowerCase();
    if (term) {
      list = list.filter(r =>
        (r.requirementReference || '').toLowerCase().includes(term) ||
        (r.warehouseName || '').toLowerCase().includes(term) ||
        (r.warehouseCode || '').toLowerCase().includes(term) ||
        (r.productSummary || '').toLowerCase().includes(term)
      );
    }

    return list;
  });

  // Filtered Execution History Computed (List 2)
  readonly filteredHistory = computed<ReplenishmentExecutionHistoryDto[]>(() => {
    let list = [...this.executionHistory()];
    const filter = this.activeHistoryFilter();

    if (filter !== 'all') {
      list = list.filter(h => {
        if (filter === 'pr-created') return h.draftPrOutcome === 'PR Created';
        if (filter === 'no-pr') return h.draftPrOutcome === 'No PR Needed' || (!h.hasAnyShortage && h.assessmentOutcome === 'Completed');
        if (filter === 'failed') return h.draftPrOutcome === 'Failed' || h.assessmentOutcome === 'Failed';
        return true;
      });
    }

    const term = this.searchHistoryTerm().trim().toLowerCase();
    if (term) {
      list = list.filter(h =>
        (h.runReference || '').toLowerCase().includes(term) ||
        (h.executedByUserName || '').toLowerCase().includes(term) ||
        (h.warehouseName || '').toLowerCase().includes(term) ||
        (h.purchaseRequisitionNumber || '').toLowerCase().includes(term) ||
        (h.comments || '').toLowerCase().includes(term)
      );
    }

    return list;
  });

  // DataTable Columns for Replenishments to Run (List 1)
  readonly requirementColumns: DataTableColumn<ReplenishmentRequirementDto>[] = [
    {
      field: 'requirementReference',
      header: 'Requirement Ref',
      sortable: true,
      width: '180px'
    },
    {
      field: 'assessmentMethodName',
      header: 'Method / Trigger',
      sortable: true,
      width: '170px'
    },
    {
      field: 'warehouseName',
      header: 'Target Facility',
      sortable: true,
      width: '210px',
      format: (_val, row) => row ? `${row.warehouseName} (${row.warehouseCode})` : '-'
    },
    {
      field: 'productSummary',
      header: 'Requirements Summary',
      width: '280px'
    },
    {
      field: 'targetDate',
      header: 'Target Date',
      sortable: true,
      width: '130px',
      format: (val) => val ? new Date(val).toLocaleDateString() : 'Immediate'
    },
    {
      field: 'status',
      header: 'Status',
      sortable: true,
      width: '150px'
    }
  ];

  readonly requirementRowActions: DataTableAction<ReplenishmentRequirementDto>[] = [
    {
      id: 'run',
      label: 'Run Replenishment',
      icon: 'pi pi-play',
      disabled: () => !this.canRunAssessment(),
      action: (row: ReplenishmentRequirementDto) => this.runReplenishmentForRequirement(row)
    }
  ];

  // DataTable Columns for Completed Replenishments (List 2)
  readonly historyColumns: DataTableColumn<ReplenishmentExecutionHistoryDto>[] = [
    {
      field: 'runReference',
      header: 'Run Ref',
      sortable: true,
      width: '170px'
    },
    {
      field: 'executedAt',
      header: 'Executed At',
      sortable: true,
      width: '160px',
      format: (val) => val ? new Date(val).toLocaleString() : '-'
    },
    {
      field: 'executedByUserName',
      header: 'Executed By',
      sortable: true,
      width: '140px'
    },
    {
      field: 'assessmentMethodName',
      header: 'Method',
      sortable: true,
      width: '170px'
    },
    {
      field: 'warehouseName',
      header: 'Target Facility',
      sortable: true,
      width: '180px',
      format: (_val, row) => row ? (row.warehouseName || row.warehouseCode || '-') : '-'
    },
    {
      field: 'totalProductsAssessed',
      header: 'Assessed / Shortage',
      width: '170px',
      format: (_val, row) => row ? `${row.totalProductsAssessed} assessed (${row.shortageLinesCount} shortage)` : '-'
    },
    {
      field: 'assessmentOutcome',
      header: 'Assessment',
      width: '120px'
    },
    {
      field: 'draftPrOutcome',
      header: 'Draft PR Outcome',
      width: '140px'
    },
    {
      field: 'purchaseRequisitionNumber',
      header: 'PR Number',
      width: '150px',
      format: (val) => val || '-'
    }
  ];

  readonly historyRowActions: DataTableAction<ReplenishmentExecutionHistoryDto>[] = [
    {
      id: 'view',
      label: 'View Details',
      icon: 'pi pi-eye',
      action: (row: ReplenishmentExecutionHistoryDto) => this.openHistoryDetail(row)
    },
    {
      id: 'inspect-pr',
      label: 'Inspect PR',
      icon: 'pi pi-external-link',
      visible: (row) => !!row.purchaseRequisitionId,
      action: (row: ReplenishmentExecutionHistoryDto) => this.inspectRequisition(row.purchaseRequisitionId || undefined)
    }
  ];

  ngOnInit(): void {
    this.subs.add(
      this.scopeService.scopeChange$.subscribe(() => {
        this.loadWarehouses();
        this.loadRequirements();
        this.loadHistory();
      })
    );
    this.loadWarehouses();
    this.loadRequirements();
    this.loadHistory();
  }

  ngOnDestroy(): void {
    this.subs.unsubscribe();
  }

  loadWarehouses(): void {
    const company = this.scopeService.selectedCompany();
    if (!company?.id) return;

    this.masterDataService.getWarehouses().subscribe({
      next: list => {
        const active = (list || []).filter(w => w.isActive !== false);
        this.warehouses.set(active);
        if (active.length > 0 && !this.selectedWarehouseId()) {
          this.selectedWarehouseId.set(active[0].warehouseId);
        }
      },
      error: err => {
        this.setError('Network', 'Failed to load warehouses', err?.message || 'Server error', 'Verify network connection and retry.', true);
      }
    });
  }

  loadRequirements(): void {
    const comp = this.scopeService.selectedCompany();
    const branch = this.scopeService.selectedBranch();
    if (!comp?.id || !branch?.id) return;

    this.requirementsLoading.set(true);
    this.inventoryService.getReplenishmentRequirements(comp.id, branch.id).subscribe({
      next: reqs => {
        this.requirementsLoading.set(false);
        this.requirements.set(reqs || []);
      },
      error: err => {
        this.requirementsLoading.set(false);
        this.handleHttpError(err, 'Failed to Load Replenishment Requirements');
      }
    });
  }

  loadHistory(): void {
    const comp = this.scopeService.selectedCompany();
    const branch = this.scopeService.selectedBranch();
    if (!comp?.id || !branch?.id) return;

    this.historyLoading.set(true);
    this.inventoryService.getReplenishmentHistory(comp.id, branch.id).subscribe({
      next: hist => {
        this.historyLoading.set(false);
        this.executionHistory.set(hist || []);
      },
      error: err => {
        this.historyLoading.set(false);
        this.handleHttpError(err, 'Failed to Load Execution History');
      }
    });
  }

  refreshAll(): void {
    this.error.set(null);
    this.loadWarehouses();
    this.loadRequirements();
    this.loadHistory();
  }

  onRequirementAction(event: { action: string; row: ReplenishmentRequirementDto }): void {
    if (event.action === 'run') {
      this.runReplenishmentForRequirement(event.row);
    }
  }

  onHistoryAction(event: { action: string; row: ReplenishmentExecutionHistoryDto }): void {
    if (event.action === 'view') {
      this.openHistoryDetail(event.row);
    } else if (event.action === 'inspect-pr') {
      this.inspectRequisition(event.row.purchaseRequisitionId || undefined);
    }
  }

  openHistoryDetail(run: ReplenishmentExecutionHistoryDto): void {
    const comp = this.scopeService.selectedCompany();
    const branch = this.scopeService.selectedBranch();
    if (!comp?.id || !branch?.id) return;

    this.historyDetailLoading.set(true);
    this.selectedHistoryDetail.set(null);
    this.historyDetailDialogVisible.set(true);

    this.inventoryService.getReplenishmentHistoryDetail(comp.id, branch.id, run.runId).subscribe({
      next: detail => {
        this.historyDetailLoading.set(false);
        this.selectedHistoryDetail.set(detail);
      },
      error: err => {
        this.historyDetailLoading.set(false);
        this.handleHttpError(err, 'Failed to Load Run Execution Details');
      }
    });
  }

  runReplenishmentForRequirement(req: ReplenishmentRequirementDto): void {
    if (!this.canRunAssessment()) {
      this.setError('Authorization', 'Assessment Execution Prohibited', 'You have view-only access. Running replenishment assessments requires INVENTORY.REPLENISH.CREATE permission.', 'Contact your administrator for replenishment execution permissions.', false);
      return;
    }

    if (req.warehouseId) {
      this.selectedWarehouseId.set(req.warehouseId);
    }

    const comp = this.scopeService.selectedCompany();
    const branch = this.scopeService.selectedBranch();
    const whId = req.warehouseId || this.selectedWarehouseId();

    if (!comp?.id || !branch?.id || !whId) {
      this.setError('Validation', 'Facility or Scope Missing', 'Target warehouse facility or operating company scope is missing.', 'Select warehouse and branch.', false);
      return;
    }

    this.isAssessing.set(true);
    this.error.set(null);
    this.createdRequisition.set(null);

    const assessReq: ReplenishmentAssessmentRequest = {
      warehouseId: whId,
      method: req.assessmentMethod,
      salesOrderId: req.sourceType === ReplenishmentSourceType.SalesOrder ? req.sourceEntityId : null,
      items: []
    };

    this.inventoryService.assessReplenishment(comp.id, branch.id, assessReq).subscribe({
      next: res => {
        this.isAssessing.set(false);
        this.assessmentResult.set(res);
        this.activeTab.set('assess');

        const rows: ReplenishmentLineRow[] = (res.lines || []).map(line => {
          const defaultOrderQty = line.shortageQuantity > 0 ? line.shortageQuantity : 0;
          const unitPrice = line.estimatedUnitPrice || 0;
          return {
            ...line,
            selected: line.hasShortage,
            orderQuantity: defaultOrderQty,
            lineTotal: Math.round(defaultOrderQty * unitPrice * 100) / 100
          };
        });

        this.lineRows.set(rows);
        // Refresh history to pick up the newly recorded assessment run
        this.loadHistory();
      },
      error: err => {
        this.isAssessing.set(false);
        this.handleHttpError(err, 'Stock Assessment Failed');
      }
    });
  }

  onWarehouseChange(whId: string): void {
    this.selectedWarehouseId.set(whId);
    this.assessmentResult.set(null);
    this.lineRows.set([]);
    this.createdRequisition.set(null);
    this.error.set(null);
  }

  runAssessment(): void {
    if (!this.canRunAssessment()) {
      this.setError('Authorization', 'Assessment Execution Prohibited', 'You have view-only access. Running replenishment assessments requires INVENTORY.REPLENISH.CREATE permission.', 'Contact your administrator for replenishment execution permissions.', false);
      return;
    }

    const comp = this.scopeService.selectedCompany();
    const branch = this.scopeService.selectedBranch();
    const whId = this.selectedWarehouseId();

    if (!comp?.id || !branch?.id) {
      this.setError('Validation', 'Company Scope Missing', 'Please select an active company and branch from the workspace header.', 'Select an active branch and company.', false);
      return;
    }

    if (!whId) {
      this.setError('Validation', 'Warehouse Required', 'Please select a target warehouse facility for assessment.', 'Select a warehouse from the dropdown.', false);
      return;
    }

    this.isAssessing.set(true);
    this.error.set(null);
    this.createdRequisition.set(null);

    // Assess demand against warehouse inventory rules
    this.masterDataService.getProducts().subscribe({
      next: prods => {
        const activeProds = (prods || []).filter(p => p.isActive !== false && p.isStockTracked !== false);
        if (activeProds.length === 0) {
          this.isAssessing.set(false);
          this.lineRows.set([]);
          return;
        }

        const assessReq: ReplenishmentAssessmentRequest = {
          warehouseId: whId,
          items: activeProds.map(p => ({
            productId: p.productId,
            requiredQuantity: 10,
            unitOfMeasureId: p.unitOfMeasureId,
            remarks: `Facility threshold evaluation for ${p.productCode}`
          }))
        };

        this.inventoryService.assessReplenishment(comp.id, branch.id, assessReq).subscribe({
          next: res => {
            this.isAssessing.set(false);
            this.assessmentResult.set(res);
            this.activeTab.set('assess');

            const rows: ReplenishmentLineRow[] = (res.lines || []).map(line => {
              const defaultOrderQty = line.shortageQuantity > 0 ? line.shortageQuantity : 0;
              const unitPrice = line.estimatedUnitPrice || 0;
              return {
                ...line,
                selected: line.hasShortage,
                orderQuantity: defaultOrderQty,
                lineTotal: Math.round(defaultOrderQty * unitPrice * 100) / 100
              };
            });

            this.lineRows.set(rows);
            this.loadHistory();
          },
          error: err => {
            this.isAssessing.set(false);
            this.handleHttpError(err, 'Stock Assessment Failed');
          }
        });
      },
      error: err => {
        this.isAssessing.set(false);
        this.handleHttpError(err, 'Product Loading Failed');
      }
    });
  }

  toggleSelectAll(): void {
    const target = !this.isAllSelected();
    this.lineRows.update(rows =>
      rows.map(r => ({
        ...r,
        selected: target
      }))
    );
  }

  toggleRow(index: number): void {
    this.lineRows.update(rows => {
      const copy = [...rows];
      copy[index] = { ...copy[index], selected: !copy[index].selected };
      return copy;
    });
  }

  onQuantityChange(index: number, newQty: number | null): void {
    const qty = Math.max(0, newQty || 0);
    this.lineRows.update(rows => {
      const copy = [...rows];
      const r = copy[index];
      const unitPrice = r.estimatedUnitPrice || 0;
      copy[index] = {
        ...r,
        orderQuantity: qty,
        lineTotal: Math.round(qty * unitPrice * 100) / 100,
        hasValidationError: qty <= 0 && r.selected,
        validationMessage: qty <= 0 && r.selected ? 'Quantity must be greater than zero.' : undefined
      };
      return copy;
    });
  }

  openConfirmDialog(): void {
    if (!this.canCreatePr()) {
      this.setError('Authorization', 'Draft PR Creation Prohibited', 'Creating replenishment Draft Purchase Requisitions requires INVENTORY.REPLENISH.CREATE permission.', 'Contact your administrator for replenishment execution permissions.', false);
      return;
    }

    const selected = this.selectedLines();
    if (selected.length === 0) {
      this.setError('Validation', 'No Lines Selected', 'Please select at least one item line to create a purchase requisition.', 'Check the checkbox for one or more items.', false);
      return;
    }

    // Validate quantities
    const invalidLine = selected.find(l => l.orderQuantity <= 0);
    if (invalidLine) {
      this.setError('Validation', 'Invalid Quantity', `Item '${invalidLine.productCode}' has a requested quantity of 0. Please specify a positive quantity.`, 'Adjust item quantity above 0.', false, invalidLine.productCode);
      return;
    }

    // Generate or maintain stable idempotency key for this batch
    if (!this.currentIdempotencyKey()) {
      const whId = this.selectedWarehouseId();
      this.currentIdempotencyKey.set(`REPL-BATCH-${whId}-${Date.now()}`);
    }

    this.confirmDialogVisible.set(true);
  }

  submitBatchPurchaseRequisition(): void {
    const comp = this.scopeService.selectedCompany();
    const branch = this.scopeService.selectedBranch();
    const whId = this.selectedWarehouseId();
    const selected = this.selectedLines();

    if (!comp?.id || !branch?.id || !whId || selected.length === 0) return;

    if (this.confirmForm.invalid) {
      this.confirmForm.markAllAsTouched();
      return;
    }

    const formVal = this.confirmForm.getRawValue();
    const key = this.currentIdempotencyKey();

    this.isSubmitting.set(true);
    this.error.set(null);

    const req: CreateReplenishmentPrRequest = {
      warehouseId: whId,
      idempotencyKey: key,
      sourceType: ReplenishmentSourceType.InventoryPlanning,
      requiredDate: formVal.requiredDate || null,
      notes: formVal.notes || 'Batch Replenishment Requisition',
      items: selected.map(l => ({
        productId: l.productId,
        requestedQuantity: l.orderQuantity,
        unitOfMeasureId: l.unitOfMeasureId,
        estimatedUnitPrice: l.estimatedUnitPrice,
        remarks: `Replenishment for ${l.productCode}`
      }))
    };

    this.inventoryService.createReplenishmentPurchaseRequisition(comp.id, branch.id, req).subscribe({
      next: res => {
        this.isSubmitting.set(false);
        this.confirmDialogVisible.set(false);
        this.createdRequisition.set(res);
        this.currentIdempotencyKey.set('');
        // Refresh history to include the created Draft PR run
        this.loadHistory();
      },
      error: err => {
        this.isSubmitting.set(false);
        this.handleHttpError(err, 'Draft Requisition Creation Failed');
      }
    });
  }

  retrySubmission(): void {
    this.error.set(null);
    this.submitBatchPurchaseRequisition();
  }

  inspectRequisition(requisitionId?: string): void {
    const id = requisitionId || this.createdRequisition()?.requisitionId;
    if (id) {
      this.router.navigate(['/app/procurement/purchase-requisitions', id]);
    }
  }

  resetWorkflow(): void {
    this.createdRequisition.set(null);
    this.assessmentResult.set(null);
    this.lineRows.set([]);
    this.error.set(null);
    this.currentIdempotencyKey.set('');
    this.activeTab.set('to-run');
  }

  private handleHttpError(err: any, fallbackTitle: string): void {
    const status = err?.status;
    const msg = err?.error?.message || err?.message || 'An unexpected error occurred.';

    if (status === 403) {
      this.setError('Authorization', 'Access Forbidden', 'You do not have the required permissions (INVENTORY.REPLENISH.CREATE) to perform this replenishment operation.', 'Request permissions from your Tenant Administrator.', false);
    } else if (status === 404) {
      this.setError('Validation', 'Resource Not Found', msg, 'Verify selected warehouse and products exist and are active.', false);
    } else if (status === 409) {
      this.setError('Conflict', 'Concurrent Modification', 'Another user or process has updated stock or submitted this replenishment requisition.', 'Click retry to reconcile with latest server state.', true);
    } else if (status === 0 || err?.name === 'TimeoutError' || msg.includes('network') || msg.includes('timeout')) {
      this.setError('Network', 'Network Communication Error', 'Connection to the server timed out. If the server already processed your request, retrying will safely retrieve the original requisition without duplication.', 'Click Retry to safely resume.', true);
    } else {
      this.setError('Server', fallbackTitle, msg, 'Verify data and retry.', true);
    }
  }

  private setError(
    category: ReplenishmentErrorInfo['category'],
    title: string,
    message: string,
    suggestedAction: string,
    canRetry: boolean,
    affectedItem?: string
  ): void {
    this.error.set({
      category,
      title,
      message,
      suggestedAction,
      canRetry,
      affectedItem
    });
  }
}
