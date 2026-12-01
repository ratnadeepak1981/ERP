import { Component, OnInit, OnDestroy, inject, signal, computed } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterLink } from '@angular/router';
import { ButtonModule } from 'primeng/button';
import { CardModule } from 'primeng/card';
import { AppPageHeaderComponent } from '../../../../shared/components/page-header/page-header.component';
import { AppDataTableComponent } from '../../../../shared/components/data-table/data-table.component';
import { AppStatusBadgeComponent } from '../../../../shared/components/status-badge/status-badge.component';
import { WorkspaceScopeService } from '../../../../core/services/workspace-scope.service';
import { MasterDataService } from '../../../../core/services/master-data.service';
import { CompanyService } from '../../../../core/services/company.service';
import { AuthService } from '../../../../core/auth/auth.service';
import { TableColumn } from '../../../../shared/models/table-column.model';
import { SalesOrderService } from '../../../../core/services/sales-order.service';
import { PurchaseOrderService } from '../../../../core/services/purchase-order.service';
import { InventoryService } from '../../../../core/services/inventory.service';
import { SalesOrderDto, SalesOrderStatus } from '../../../../core/models/sales-order.models';
import { PurchaseOrderStatus } from '../../../../core/models/purchase-order.models';
import { CustomerItem } from '../../../../core/models/scope.models';
import { Subscription, forkJoin, of } from 'rxjs';
import { catchError } from 'rxjs/operators';

@Component({
  selector: 'app-dashboard',
  standalone: true,
  imports: [
    CommonModule,
    RouterLink,
    ButtonModule,
    CardModule,
    AppPageHeaderComponent,
    AppDataTableComponent,
    AppStatusBadgeComponent
  ],
  templateUrl: './dashboard.component.html',
  styleUrl: './dashboard.component.scss'
})
export class DashboardComponent implements OnInit, OnDestroy {
  readonly scopeService = inject(WorkspaceScopeService);
  readonly masterDataService = inject(MasterDataService);
  readonly companyService = inject(CompanyService);
  readonly authService = inject(AuthService);
  readonly salesOrderService = inject(SalesOrderService);
  readonly purchaseOrderService = inject(PurchaseOrderService);
  readonly inventoryService = inject(InventoryService);
  private readonly subs = new Subscription();

  readonly liveProductCount = signal<number>(0);
  readonly liveSupplierCount = signal<number>(0);
  readonly liveWarehouseCount = signal<number>(0);
  readonly liveCompanyCount = signal<number>(0);

  readonly breadcrumbs = [
    { label: 'Workspace', routerLink: '/app/dashboard' },
    { label: 'Operations Overview' }
  ];

  readonly loading = signal<boolean>(false);
  readonly error = signal<string | null>(null);
  readonly inventoryValue = signal<number>(0);
  readonly lowStockCount = signal<number>(0);
  readonly salesOrders = signal<SalesOrderDto[]>([]);
  readonly purchaseOrders = signal<any[]>([]);

  readonly kpiCards = computed(() => {
    const currency = this.scopeService.selectedCompany()?.currency || 'LKR';
    const activeSales = this.salesOrders().filter(order =>
      Number(order.status) === SalesOrderStatus.Submitted ||
      Number(order.status) === SalesOrderStatus.Confirmed ||
      String(order.status).toLowerCase() === 'submitted' ||
      String(order.status).toLowerCase() === 'confirmed'
    );
    const activeSalesValue = activeSales.reduce((sum, order) => sum + (Number(order.totalAmount) || 0), 0);
    const openPurchases = this.purchaseOrders().filter(order =>
      Number(order.status) === PurchaseOrderStatus.Submitted ||
      Number(order.status) === PurchaseOrderStatus.Approved ||
      String(order.status).toLowerCase() === 'submitted' ||
      String(order.status).toLowerCase() === 'approved'
    );
    const openPurchaseValue = openPurchases.reduce((sum, order) => sum + (Number(order.totalAmount) || 0), 0);

    return [
      {
        title: 'Inventory Valuation',
        value: `${currency} ${this.inventoryValue().toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`,
        trend: this.loading() ? 'Loading' : 'Current stock value',
        trendPositive: true,
        subtext: 'Persistent inventory ledger',
        icon: 'pi pi-box',
        accentColor: '#0f6cbd'
      },
      {
        title: 'Active Sales Orders',
        value: `${activeSales.length} Orders`,
        trend: `${currency} ${activeSalesValue.toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`,
        trendPositive: true,
        subtext: 'Submitted or confirmed',
        icon: 'pi pi-shopping-bag',
        accentColor: '#107c41'
      },
      {
        title: 'Open Purchase Orders',
        value: `${openPurchases.length} Orders`,
        trend: `${currency} ${openPurchaseValue.toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`,
        trendPositive: false,
        subtext: 'Submitted or approved',
        icon: 'pi pi-shopping-cart',
        accentColor: '#b74700'
      },
      {
        title: 'Replenishment Signals',
        value: `${this.lowStockCount()} SKUs Low`,
        trend: this.lowStockCount() > 0 ? 'Action Required' : 'No Low Stock',
        trendPositive: this.lowStockCount() === 0,
        subtext: 'Current inventory threshold',
        icon: 'pi pi-exclamation-circle',
        accentColor: '#c42b1c'
      }
    ];
  });

  readonly recentOrdersColumns: TableColumn<SalesOrderDto>[] = [
    { field: 'orderNumber', header: 'Order #', width: '130px', sortable: true },
    {
      field: 'customerName',
      header: 'Customer',
      sortable: true,
      format: (_, row) => row.customerName || 'Standard Customer'
    },
    { field: 'orderDate', header: 'Date', width: '110px' },
    { field: 'items', header: 'Items', width: '80px', align: 'center', format: (val: any) => String(val?.length ?? 0) },
    { field: 'totalAmount', header: 'Total Value', type: 'currency', align: 'right', sortable: true },
    {
      field: 'status',
      header: 'Status',
      type: 'badge',
      width: '120px',
      badgeSeverityMap: (val: string) => {
        switch (val) {
          case 'Fulfilled': return 'success';
          case 'Shipped': return 'info';
          case 'Confirmed':
          case 'Processing': return 'warning';
          case 'Cancelled': return 'danger';
          default: return 'neutral';
        }
      }
    }
  ];

  readonly displayedOrders = computed(() => this.salesOrders().slice(0, 5));

  // KPI cards reflect active scope status
  readonly displayedKpiCards = computed(() => {
    if (!this.scopeService.hasCompany()) {
      return [
        {
          title: 'Inventory Valuation',
          value: '$0.00',
          trend: 'Setup Required',
          trendPositive: false,
          subtext: 'Select an operating company',
          icon: 'pi pi-box',
          accentColor: '#64748b'
        },
        {
          title: 'Active Sales Orders',
          value: '0 Orders',
          trend: '$0.00',
          trendPositive: false,
          subtext: 'Select an operating company',
          icon: 'pi pi-shopping-bag',
          accentColor: '#64748b'
        },
        {
          title: 'Open Purchase Orders',
          value: '0 Orders',
          trend: '$0.00',
          trendPositive: false,
          subtext: 'Select an operating company',
          icon: 'pi pi-shopping-cart',
          accentColor: '#64748b'
        },
        {
          title: 'Replenishment Signals',
          value: '0 SKUs Low',
          trend: 'No Scope',
          trendPositive: false,
          subtext: 'Select an operating company',
          icon: 'pi pi-exclamation-circle',
          accentColor: '#64748b'
        }
      ];
    }
    return this.kpiCards();
  });

  ngOnInit(): void {
    this.loadRealCounts();
    this.loadScopedDashboard();
    this.subs.add(
      this.scopeService.scopeChange$.subscribe(() => this.loadScopedDashboard())
    );
  }

  ngOnDestroy(): void {
    this.subs.unsubscribe();
  }

  loadScopedDashboard(): void {
    const company = this.scopeService.selectedCompany();
    const branch = this.scopeService.selectedBranch();
    if (!company || !branch) {
      this.salesOrders.set([]);
      this.purchaseOrders.set([]);
      this.inventoryValue.set(0);
      this.lowStockCount.set(0);
      this.error.set(null);
      this.loading.set(false);
      return;
    }

    this.loading.set(true);
    this.error.set(null);
    forkJoin({
      sales: this.salesOrderService.getOrders(company.id, branch.id).pipe(
        catchError(err => {
          this.error.set(err?.error?.message || err?.message || 'Failed to load scoped sales orders.');
          return of([] as SalesOrderDto[]);
        })
      ),
      customers: this.masterDataService.getCustomers().pipe(
        catchError(() => of([] as CustomerItem[]))
      ),
      purchases: this.purchaseOrderService.getOrders(company.id, branch.id).pipe(
        catchError(err => {
          this.error.set(err?.error?.message || err?.message || 'Failed to load scoped purchase orders.');
          return of([]);
        })
      ),
      inventory: this.inventoryService.getSummary().pipe(
        catchError(err => {
          this.error.set(err?.error?.message || err?.message || 'Failed to load inventory summary.');
          return of(null);
        })
      )
    }).subscribe({
      next: ({ sales, purchases, customers, inventory }) => {
        const customerNames = new Map<string, string>();
        for (const customer of customers || []) {
          if (customer?.customerId && customer.customerName) {
            customerNames.set(customer.customerId, customer.customerName);
          }
        }

        this.salesOrders.set(
          (sales || []).map(order => ({
            ...order,
            customerName:
              order.customerName ||
              customerNames.get(order.customerId) ||
              'Standard Customer'
          }))
        );
        this.purchaseOrders.set(purchases);
        this.inventoryValue.set(inventory?.totalInventoryValue ?? 0);
        this.lowStockCount.set(inventory?.lowStockItems ?? 0);
        this.loading.set(false);
      }
    });
  }

  loadRealCounts(): void {
    this.masterDataService.getProducts().subscribe({
      next: (prods) => this.liveProductCount.set(prods.length),
      error: () => {}
    });

    this.masterDataService.getSuppliers().subscribe({
      next: (sups) => this.liveSupplierCount.set(sups.length),
      error: () => {}
    });

    this.masterDataService.getWarehouses().subscribe({
      next: (whs) => this.liveWarehouseCount.set(whs.length),
      error: () => {}
    });

    this.companyService.getCompanies().subscribe({
      next: (comps) => this.liveCompanyCount.set(comps.length),
      error: () => {}
    });
  }
}
