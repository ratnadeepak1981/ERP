import { ComponentFixture, TestBed, getTestBed } from '@angular/core/testing';
import {
  BrowserTestingModule,
  platformBrowserTesting
} from '@angular/platform-browser/testing';
import { signal } from '@angular/core';
import { provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { describe, it, expect, beforeEach, vi } from 'vitest';
import { CustomerDashboardComponent } from './customer-dashboard.component';
import { AuthService } from '../../../../core/auth/auth.service';
import { TenantContextService } from '../../../../core/services/tenant-context.service';
import { CustomerOrderService } from '../../../../core/services/customer-order.service';
import { CustomerQuotationService } from '../../../../core/services/customer-quotation.service';
import { CustomerAddressService } from '../../../../core/services/customer-address.service';

if (typeof (globalThis as any).document === 'undefined') {
  (globalThis as any).document = {
    createElement: () => ({ style: {} }),
    querySelector: () => null,
    querySelectorAll: () => [],
    documentElement: {
      classList: {
        remove: () => {},
        add: () => {},
        contains: () => false
      }
    },
    body: {
      querySelector: () => null,
      querySelectorAll: () => [],
      appendChild: () => {},
      removeChild: () => {}
    },
    location: { href: 'http://localhost' }
  };
  (globalThis as any).window = globalThis;
}

try {
  getTestBed().initTestEnvironment(
    BrowserTestingModule,
    platformBrowserTesting()
  );
} catch {
  // Already initialized in test environment
}

describe('CustomerDashboardComponent', () => {
  let component: CustomerDashboardComponent;
  let mockAuthService: any;
  let mockTenantContext: any;
  let mockCustomerOrderService: any;
  let mockCustomerQuotationService: any;
  let mockCustomerAddressService: any;
  let isCompanySignal: ReturnType<typeof signal<boolean>>;
  let isIndividualSignal: ReturnType<typeof signal<boolean>>;

  beforeEach(() => {
    TestBed.resetTestingModule();

    isCompanySignal = signal(false);
    isIndividualSignal = signal(true);

    mockAuthService = {
      currentUser: signal({
        email: 'retail.buyer@example.com',
        roles: ['CUSTOMER_INDIVIDUAL']
      }),
      isCustomerIndividual: isIndividualSignal,
      isCustomerCompany: isCompanySignal
    };

    mockTenantContext = {
      currentTenant: signal({
        name: 'Nova Dynamics Ltd',
        subdomain: 'nova'
      }),
      subdomain: signal('nova')
    };

    mockCustomerOrderService = {
      getDashboard: vi.fn().mockReturnValue(of({
        totalOrdersCount: 2,
        activeOrdersCount: 2,
        pendingQuotesCount: 1,
        dispatchedShipmentsCount: 0,
        recentOrders: [
          {
            orderId: 'so-1',
            orderNumber: 'SO-QT-2026-0004',
            orderDate: '2026-11-29T09:59:42Z',
            status: 'Confirmed',
            currency: 'USD',
            totalAmount: 148750.00,
            itemCount: 3
          }
        ],
        alerts: []
      })),
      getOrders: vi.fn().mockReturnValue(of([
        {
          orderId: 'so-1',
          orderNumber: 'SO-QT-2026-0004',
          orderDate: '2026-11-29T09:59:42Z',
          status: 'Confirmed',
          currency: 'USD',
          totalAmount: 148750.00,
          itemCount: 3
        }
      ]))
    };

    mockCustomerQuotationService = {
      getQuotations: vi.fn().mockReturnValue(of([]))
    };

    mockCustomerAddressService = {
      getAddresses: vi.fn().mockReturnValue(of([{ id: 'addr-1', addressLine1: '123 Main St' }]))
    };

    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        { provide: AuthService, useValue: mockAuthService },
        { provide: TenantContextService, useValue: mockTenantContext },
        { provide: CustomerOrderService, useValue: mockCustomerOrderService },
        { provide: CustomerQuotationService, useValue: mockCustomerQuotationService },
        { provide: CustomerAddressService, useValue: mockCustomerAddressService }
      ]
    });

    component = TestBed.runInInjectionContext(() => new CustomerDashboardComponent());
  });

  it('should create CustomerDashboardComponent and render retail badge', () => {
    expect(component).toBeTruthy();
    expect(component.isOrganisation()).toBe(false);
    expect(component.userEmail()).toBe('retail.buyer@example.com');
  });

  it('should render corporate B2B badge when user is company customer', () => {
    isCompanySignal.set(true);
    isIndividualSignal.set(false);

    expect(component.isOrganisation()).toBe(true);
  });

  it('should fetch and render real orders data on init', () => {
    component.ngOnInit();

    expect(mockCustomerOrderService.getDashboard).toHaveBeenCalled();
    expect(component.activeOrdersCount()).toBe(2);
    expect(component.recentOrders().length).toBe(1);
    expect(component.recentOrders()[0].orderNumber).toBe('SO-QT-2026-0004');
    expect(component.recentOrders()[0].statusLabel).toBe('In Production');
  });
});


