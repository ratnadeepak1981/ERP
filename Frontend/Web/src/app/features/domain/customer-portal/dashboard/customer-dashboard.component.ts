import { Component, OnInit, inject, signal, computed } from '@angular/core';
import { CommonModule } from '@angular/common';
import { Router, RouterLink } from '@angular/router';
import { AppDataTableComponent } from '../../../../shared/components/data-table/data-table.component';
import { AuthService } from '../../../../core/auth/auth.service';
import { TenantContextService } from '../../../../core/services/tenant-context.service';
import { CustomerOrderService } from '../../../../core/services/customer-order.service';
import { CustomerQuotationService } from '../../../../core/services/customer-quotation.service';
import { CustomerAddressService } from '../../../../core/services/customer-address.service';
import { CustomerOrderSummaryDto } from '../../../../core/models/customer-order.models';
import { DataTableColumn, DataTableAction } from '../../../../shared/models/data-table-config.model';

export interface RecentOrderRow {
  id?: string;
  orderNumber: string;
  orderDate: string;
  itemsCount: number;
  totalAmount: string;
  status: 'active' | 'warning' | 'info' | 'success';
  statusLabel: string;
}


@Component({
  selector: 'app-customer-dashboard',
  standalone: true,
  imports: [CommonModule, RouterLink, AppDataTableComponent],
  template: `
    <div class="customer-dashboard">
      <!-- Welcome Header -->
      <section class="welcome-banner erp-card">
        <div class="banner-left">
          <div class="user-avatar-badge">
            <i [class]="isOrganisation() ? 'pi pi-building' : 'pi pi-user'"></i>
          </div>
          <div>
            <div class="badge-row">
              <span class="account-badge" [class.b2b]="isOrganisation()">
                {{ isOrganisation() ? 'Corporate B2B Account' : 'Individual Retail Account' }}
              </span>
              <span class="tenant-tag">{{ tenantName() }}</span>
            </div>
            <h1>Welcome, {{ userEmail() }}</h1>
            <p>Access your product catalogues, track active orders, and manage requisitions.</p>
          </div>
        </div>

        <div class="banner-right">
          <a routerLink="/customer-portal/catalog" class="erp-button erp-button-primary">
            <i class="pi pi-shopping-bag"></i>
            <span>Browse Products</span>
          </a>
        </div>
      </section>

      <!-- KPI Summary Cards -->
      <section class="kpi-grid">
        <div class="kpi-card erp-card">
          <div class="kpi-icon blue">
            <i class="pi pi-receipt"></i>
          </div>
          <div class="kpi-info">
            <span class="kpi-label">Active Orders</span>
            <span class="kpi-value">{{ activeOrdersCount() }}</span>
            <span class="kpi-sub">Fulfillment in progress</span>
          </div>
        </div>

        <div class="kpi-card erp-card">
          <div class="kpi-icon green">
            <i class="pi pi-check-circle"></i>
          </div>
          <div class="kpi-info">
            <span class="kpi-label">Delivered Orders</span>
            <span class="kpi-value">{{ deliveredOrdersCount() }}</span>
            <span class="kpi-sub">Total fulfilled orders</span>
          </div>
        </div>

        @if (isOrganisation()) {
          <div class="kpi-card erp-card">
            <div class="kpi-icon purple">
              <i class="pi pi-file-edit"></i>
            </div>
            <div class="kpi-info">
              <span class="kpi-label">Open Quotations</span>
              <span class="kpi-value">{{ pendingQuotesCount() }}</span>
              <span class="kpi-sub">Awaiting commercial review</span>
            </div>
          </div>
        } @else {
          <div class="kpi-card erp-card">
            <div class="kpi-icon purple">
              <i class="pi pi-map-marker"></i>
            </div>
            <div class="kpi-info">
              <span class="kpi-label">Saved Addresses</span>
              <span class="kpi-value">{{ savedAddressesCount() }}</span>
              <span class="kpi-sub">Default delivery location</span>
            </div>
          </div>
        }

        <div class="kpi-card erp-card">
          <div class="kpi-icon orange">
            <i class="pi pi-shield"></i>
          </div>
          <div class="kpi-info">
            <span class="kpi-label">Account Status</span>
            <span class="kpi-value status-active">Verified</span>
            <span class="kpi-sub">Ready for ordering</span>
          </div>
        </div>
      </section>

      <!-- Main Dashboard Grid -->
      <div class="dashboard-columns">
        <!-- Recent Orders Section -->
        <section class="orders-section erp-card">
          <div class="section-head">
            <div class="head-title">
              <i class="pi pi-clock"></i>
              <h2>Recent Orders</h2>
            </div>
            <a routerLink="/customer-portal/orders" class="erp-button erp-button-secondary erp-button-sm">
              View All Orders
            </a>
          </div>

          <app-data-table
            [data]="recentOrders()"
            [columns]="tableColumns"
            [rowActions]="tableActions"
            rowKey="orderNumber"
            [loading]="loading()"
            [paginator]="false"
            [showGlobalSearch]="false"
            [showColumnChooser]="false"
            [showExport]="false"
            [showViewSwitcher]="false"
            emptyTitle="No recent orders"
            emptyDescription="No orders found."
            (rowClick)="navigateToOrder($event)"
          ></app-data-table>
        </section>

        <!-- Quick Access & Highlights -->
        <section class="actions-section erp-card">
          <div class="section-head">
            <div class="head-title">
              <i class="pi pi-bolt"></i>
              <h2>Quick Actions</h2>
            </div>
          </div>

          <div class="quick-links-list">
            <a routerLink="/customer-portal/catalog" class="quick-link-item">
              <div class="link-icon">
                <i class="pi pi-shopping-bag"></i>
              </div>
              <div class="link-text">
                <strong>Explore Product Catalogue</strong>
                <span>Browse live stock, prices, and specifications</span>
              </div>
              <i class="pi pi-chevron-right chevron"></i>
            </a>

            <a routerLink="/customer-portal/cart" class="quick-link-item">
              <div class="link-icon">
                <i class="pi pi-shopping-cart"></i>
              </div>
              <div class="link-text">
                <strong>View Shopping Cart</strong>
                <span>Review staged items and commercial totals</span>
              </div>
              <i class="pi pi-chevron-right chevron"></i>
            </a>

            @if (isOrganisation()) {
              <a routerLink="/customer-portal/quotations" class="quick-link-item">
                <div class="link-icon">
                  <i class="pi pi-file-edit"></i>
                </div>
                <div class="link-text">
                  <strong>Corporate Quotations</strong>
                  <span>Track RFQs and formal sales quotations</span>
                </div>
                <i class="pi pi-chevron-right chevron"></i>
              </a>
            }

            <a routerLink="/customer-portal/addresses" class="quick-link-item">
              <div class="link-icon">
                <i class="pi pi-map-marker"></i>
              </div>
              <div class="link-text">
                <strong>Delivery Addresses</strong>
                <span>Manage shipping destinations and contacts</span>
              </div>
              <i class="pi pi-chevron-right chevron"></i>
            </a>
          </div>
        </section>
      </div>
    </div>
  `,
  styles: [`
    .customer-dashboard {
      display: flex;
      flex-direction: column;
      gap: var(--erp-space-5);
    }

    .welcome-banner {
      display: flex;
      align-items: center;
      justify-content: space-between;
      flex-wrap: wrap;
      gap: var(--erp-space-4);
      padding: var(--erp-space-5);
      border-left: 4px solid var(--erp-primary);

      .banner-left {
        display: flex;
        align-items: center;
        gap: var(--erp-space-4);

        .user-avatar-badge {
          width: 52px;
          height: 52px;
          border-radius: var(--erp-radius-md);
          background-color: var(--erp-primary-light);
          color: var(--erp-primary);
          display: flex;
          align-items: center;
          justify-content: center;
          font-size: 24px;
        }

        .badge-row {
          display: flex;
          align-items: center;
          gap: var(--erp-space-2);
          margin-bottom: 4px;

          .account-badge {
            font-size: 0.72rem;
            font-weight: 700;
            text-transform: uppercase;
            padding: 2px 8px;
            border-radius: 12px;
            background-color: var(--erp-primary-light);
            color: var(--erp-primary);

            &.b2b {
              background-color: rgba(139, 92, 246, 0.15);
              color: #7c3aed;
            }
          }

          .tenant-tag {
            font-size: 0.78rem;
            color: var(--erp-text-secondary);
          }
        }

        h1 {
          font-size: 1.35rem;
          font-weight: 700;
          margin: 0 0 2px 0;
          color: var(--erp-text-main);
        }

        p {
          font-size: 0.88rem;
          color: var(--erp-text-secondary);
          margin: 0;
        }
      }
    }

    .kpi-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
      gap: var(--erp-space-4);

      .kpi-card {
        display: flex;
        align-items: center;
        gap: var(--erp-space-3);
        padding: var(--erp-space-4);

        .kpi-icon {
          width: 48px;
          height: 48px;
          border-radius: var(--erp-radius-md);
          display: flex;
          align-items: center;
          justify-content: center;
          font-size: 20px;

          &.blue {
            background-color: rgba(0, 120, 212, 0.12);
            color: #0078d4;
          }
          &.green {
            background-color: rgba(16, 185, 129, 0.12);
            color: #10b981;
          }
          &.purple {
            background-color: rgba(139, 92, 246, 0.12);
            color: #8b5cf6;
          }
          &.orange {
            background-color: rgba(245, 158, 11, 0.12);
            color: #f59e0b;
          }
        }

        .kpi-info {
          display: flex;
          flex-direction: column;

          .kpi-label {
            font-size: 0.78rem;
            color: var(--erp-text-secondary);
            font-weight: 500;
          }

          .kpi-value {
            font-size: 1.4rem;
            font-weight: 700;
            color: var(--erp-text-main);
            line-height: 1.2;

            &.status-active {
              color: #10b981;
              font-size: 1.1rem;
            }
          }

          .kpi-sub {
            font-size: 0.72rem;
            color: var(--erp-text-muted);
          }
        }
      }
    }

    .dashboard-columns {
      display: grid;
      grid-template-columns: 1.7fr 1fr;
      gap: var(--erp-space-4);

      @media (max-width: 960px) {
        grid-template-columns: 1fr;
      }
    }

    .section-head {
      display: flex;
      align-items: center;
      justify-content: space-between;
      margin-bottom: var(--erp-space-4);
      padding-bottom: var(--erp-space-3);
      border-bottom: 1px solid var(--erp-border-subtle);

      .head-title {
        display: flex;
        align-items: center;
        gap: var(--erp-space-2);
        color: var(--erp-primary);

        h2 {
          font-size: 1.05rem;
          font-weight: 600;
          margin: 0;
          color: var(--erp-text-main);
        }
      }
    }

    .quick-links-list {
      display: flex;
      flex-direction: column;
      gap: var(--erp-space-2);

      .quick-link-item {
        display: flex;
        align-items: center;
        gap: var(--erp-space-3);
        padding: var(--erp-space-3);
        border: 1px solid var(--erp-border);
        border-radius: var(--erp-radius-md);
        text-decoration: none;
        color: inherit;
        transition: all 0.15s ease;

        .link-icon {
          width: 38px;
          height: 38px;
          border-radius: var(--erp-radius-sm);
          background-color: var(--erp-bg-subtle);
          color: var(--erp-primary);
          display: flex;
          align-items: center;
          justify-content: center;
          font-size: 1.1rem;
        }

        .link-text {
          flex: 1;
          display: flex;
          flex-direction: column;

          strong {
            font-size: 0.88rem;
            color: var(--erp-text-main);
          }

          span {
            font-size: 0.75rem;
            color: var(--erp-text-secondary);
          }
        }

        .chevron {
          color: var(--erp-text-muted);
          font-size: 0.8rem;
        }

        &:hover {
          border-color: var(--erp-primary);
          background-color: var(--erp-bg-subtle);

          .chevron {
            color: var(--erp-primary);
          }
        }
      }
    }
  `]
})
export class CustomerDashboardComponent implements OnInit {
  readonly authService = inject(AuthService);
  readonly tenantContext = inject(TenantContextService);
  private readonly router = inject(Router);
  private readonly customerOrderService = inject(CustomerOrderService);
  private readonly customerQuotationService = inject(CustomerQuotationService);
  private readonly customerAddressService = inject(CustomerAddressService);

  readonly loading = signal<boolean>(false);
  readonly activeOrdersCount = signal<number>(0);
  readonly deliveredOrdersCount = signal<number>(0);
  readonly pendingQuotesCount = signal<number>(0);
  readonly savedAddressesCount = signal<number>(0);

  readonly userEmail = computed(() => {
    return this.authService.currentUser()?.email || 'Customer';
  });

  readonly isOrganisation = computed(() => {
    return this.authService.isCustomerCompany();
  });

  readonly tenantName = computed(() => {
    return this.tenantContext.currentTenant()?.name || this.tenantContext.subdomain() || 'Alpha Manufacturing Ltd';
  });

  readonly recentOrders = signal<RecentOrderRow[]>([]);

  readonly tableColumns: DataTableColumn<RecentOrderRow>[] = [
    {
      field: 'orderNumber',
      header: 'Order Ref',
      sortable: true,
      width: '140px'
    },
    {
      field: 'orderDate',
      header: 'Date',
      sortable: true,
      width: '120px'
    },
    {
      field: 'itemsCount',
      header: 'Items',
      sortable: true,
      width: '100px',
      format: (val: any) => `${val} items`
    },
    {
      field: 'totalAmount',
      header: 'Amount',
      sortable: true,
      align: 'right',
      width: '120px'
    },
    {
      field: 'status',
      header: 'Status',
      sortable: true,
      width: '140px',
      type: 'badge',
      badgeSeverityMap: (val: any) =>
        val === 'active' ? 'info' : val === 'success' ? 'success' : val === 'warning' ? 'warning' : 'neutral',
      format: (val: any, row?: RecentOrderRow) => row?.statusLabel || String(val)
    },
    {
      field: 'id',
      header: 'Actions',
      width: '100px',
      type: 'actions'
    }
  ];

  readonly tableActions: DataTableAction<RecentOrderRow>[] = [
    {
      id: 'view',
      label: 'Details',
      icon: 'pi pi-eye',
      severity: 'secondary',
      action: (row: RecentOrderRow) => this.navigateToOrder(row)
    }
  ];

  ngOnInit(): void {
    this.loadDashboardData();
  }

  loadDashboardData(): void {
    this.loading.set(true);

    // 1. Fetch dashboard KPI counts and recent orders
    this.customerOrderService.getDashboard().subscribe({
      next: (dashboard) => {
        if (dashboard) {
          this.activeOrdersCount.set(dashboard.activeOrdersCount ?? 0);
          this.pendingQuotesCount.set(dashboard.pendingQuotesCount ?? 0);

          if (dashboard.recentOrders && dashboard.recentOrders.length > 0) {
            this.recentOrders.set(dashboard.recentOrders.map(o => this.mapOrderRow(o)));
          }
        }
        this.loading.set(false);
      },
      error: () => {
        this.loading.set(false);
      }
    });

    // 2. Fetch all orders to compute delivered count and fallback orders if needed
    this.customerOrderService.getOrders().subscribe({
      next: (orders) => {
        if (orders) {
          const delivered = orders.filter(o =>
            (o.status || '').toLowerCase() === 'delivered' ||
            (o.latestShipmentStatus || '').toLowerCase() === 'delivered'
          ).length;
          this.deliveredOrdersCount.set(delivered);

          if (this.recentOrders().length === 0 && orders.length > 0) {
            this.recentOrders.set(orders.slice(0, 5).map(o => this.mapOrderRow(o)));
          }
        }
      },
      error: () => {}
    });

    // 3. For organizations, load open quotation requests count
    if (this.isOrganisation()) {
      this.customerQuotationService.getQuotations().subscribe({
        next: (quotes) => {
          if (quotes) {
            // Count active requests (Submitted / Under Review or Sent proposals)
            const open = quotes.filter(q => q.status === 2 || q.status === 5).length;
            if (open > 0 || this.pendingQuotesCount() === 0) {
              this.pendingQuotesCount.set(open);
            }
          }
        },
        error: () => {}
      });
    } else {
      // 4. For individual retail accounts, load saved addresses count
      this.customerAddressService.getAddresses().subscribe({
        next: (addrs) => {
          if (addrs) {
            this.savedAddressesCount.set(addrs.length);
          }
        },
        error: () => {}
      });
    }
  }

  private mapOrderRow(dto: CustomerOrderSummaryDto): RecentOrderRow {
    const rawStatus = (dto.status || '').toLowerCase();
    let badgeStatus: 'active' | 'warning' | 'info' | 'success' = 'info';
    let label = dto.status || 'Active';

    if (rawStatus === 'delivered' || rawStatus === 'fulfilled' || rawStatus === 'completed') {
      badgeStatus = 'success';
      label = 'Delivered';
    } else if (rawStatus === 'shipped' || rawStatus === 'dispatched') {
      badgeStatus = 'success';
      label = 'Shipped';
    } else if (rawStatus === 'confirmed') {
      badgeStatus = 'active';
      label = 'In Production';
    } else if (rawStatus === 'submitted' || rawStatus === 'draft') {
      badgeStatus = 'warning';
      label = rawStatus === 'submitted' ? 'Submitted' : 'Draft';
    } else if (rawStatus === 'cancelled') {
      badgeStatus = 'warning';
      label = 'Cancelled';
    }

    const dateStr = dto.orderDate
      ? new Date(dto.orderDate).toLocaleDateString('en-GB', { day: '2-digit', month: 'short', year: 'numeric' })
      : '—';

    const currencySymbol = dto.currency === 'USD' ? '$' : (dto.currency ? `${dto.currency} ` : '$');
    const amountStr = typeof dto.totalAmount === 'number'
      ? `${currencySymbol}${dto.totalAmount.toLocaleString('en-US', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`
      : `${currencySymbol}0.00`;

    return {
      id: dto.orderId,
      orderNumber: dto.orderNumber,
      orderDate: dateStr,
      itemsCount: dto.itemCount ?? 0,
      totalAmount: amountStr,
      status: badgeStatus,
      statusLabel: label
    };
  }

  navigateToOrder(row?: RecentOrderRow): void {
    this.router.navigate(['/customer-portal/orders']);
  }
}


