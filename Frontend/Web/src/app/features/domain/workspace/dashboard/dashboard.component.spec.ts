import { describe, it, expect, beforeEach } from 'vitest';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { DashboardComponent } from './dashboard.component';

describe('DashboardComponent', () => {
  let component: DashboardComponent;
  let fixture: ComponentFixture<DashboardComponent>;
  let httpMock: HttpTestingController;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [DashboardComponent],
      providers: [provideRouter([]), provideHttpClient(), provideHttpClientTesting()]
    }).compileComponents();

    fixture = TestBed.createComponent(DashboardComponent);
    component = fixture.componentInstance;
    httpMock = TestBed.inject(HttpTestingController);
  });

  it('should create dashboard and render KPI cards', () => {
    fixture.detectChanges();
    expect(component.kpiCards().length).toBe(4);
    const compiled = fixture.nativeElement as HTMLElement;
    expect(compiled.querySelector('.kpi-title')?.textContent).toContain('Inventory Valuation');
  });

  it('should initialize recent orders list', () => {
    expect(component.displayedOrders().length).toBe(0);
  });

  function applyScope(): void {
    component.scopeService.selectedCompany.set({ id: 'company-1', name: 'Test Company' } as any);
    component.scopeService.selectedBranch.set({ id: 'branch-1', name: 'Test Branch' } as any);
  }

  function flushScopedRequests(sales: unknown[], customers: unknown[]): void {
    httpMock.expectOne(req => req.url.includes('/sales-orders')).flush({ data: sales });
    httpMock.expectOne(req => req.url.includes('/customers')).flush({ data: customers });
    httpMock.expectOne(req => req.url.includes('/purchase-orders')).flush({ data: [] });
    httpMock
      .expectOne(req => req.url.includes('/inventory/summary'))
      .flush({ data: { totalInventoryValue: 0, lowStockItems: 0 } });
  }

  it('should resolve customer names and fall back when the customer is missing', () => {
    applyScope();
    component.loadScopedDashboard();

    flushScopedRequests(
      [
        { orderNumber: 'SO-2026-2267', customerId: 'cust-1', totalAmount: 100 },
        { orderNumber: 'SO-2026-2566', customerId: 'cust-1', totalAmount: 50 },
        { orderNumber: 'SO-2026-2510', customerId: 'cust-2', totalAmount: 75 },
        { orderNumber: 'SO-2026-9999', customerId: 'missing-customer', totalAmount: 25 }
      ],
      [
        { customerId: 'cust-1', customerName: 'Acme Traders', customerCode: 'C-1', isActive: true },
        { customerId: 'cust-2', customerName: 'Beta Supplies', customerCode: 'C-2', isActive: true }
      ]
    );

    const orders = component.salesOrders();
    expect(orders.map(order => order.customerName)).toEqual([
      'Acme Traders',
      'Acme Traders',
      'Beta Supplies',
      'Standard Customer'
    ]);
    expect(orders[0].customerId).toBe('cust-1');
    expect(component.displayedOrders().length).toBe(4);
    httpMock.verify();
  });

  it('should render the resolved customer name instead of the customer id', () => {
    const customerColumn = component.recentOrdersColumns.find(column => column.header === 'Customer');

    expect(customerColumn?.field).toBe('customerName');
    expect(customerColumn?.format?.('', { customerId: 'cust-1', customerName: 'Acme Traders' } as any))
      .toBe('Acme Traders');
    expect(customerColumn?.format?.('', { customerId: 'cust-1' } as any)).toBe('Standard Customer');
  });
});
