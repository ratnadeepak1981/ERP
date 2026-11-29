import '@angular/compiler';
import { describe, it, expect, beforeEach, vi } from 'vitest';
import { Injector, runInInjectionContext } from '@angular/core';
import { FormBuilder } from '@angular/forms';
import { Router } from '@angular/router';
import { HttpClient } from '@angular/common/http';
import { of, throwError } from 'rxjs';
import { CustomerQuotationRequestComponent } from './customer-quotation-request.component';
import { CustomerQuotationService } from '../../../../../core/services/customer-quotation.service';
import { CustomerAddressService } from '../../../../../core/services/customer-address.service';
import { EcommerceCatalogueService } from '../../../../../core/services/ecommerce-catalogue.service';
import { TenantContextService } from '../../../../../core/services/tenant-context.service';
import { AuthService } from '../../../../../core/auth/auth.service';
import { PublicEcommerceProductDto } from '../../../../../core/models/ecommerce-catalogue.models';

describe('CustomerQuotationRequestComponent', () => {
  let component: CustomerQuotationRequestComponent;
  let mockHttp: any;
  let mockQuotationService: any;
  let mockAddressService: any;
  let mockCatalogueService: any;
  let mockTenantContext: any;
  let mockAuthService: any;
  let mockRouter: any;

  const mockProducts: PublicEcommerceProductDto[] = [
    {
      productId: 'prod-001',
      productCode: 'RET-001',
      productName: 'Samba Rice 5kg Pack',
      unitOfMeasure: 'BAG',
      sellingPrice: 12.50,
      currency: 'USD',
      onlineDescription: 'Premium Samba Rice'
    },
    {
      productId: 'prod-002',
      productCode: 'RET-002',
      productName: 'Pure Vegetable Cooking Oil 1L',
      unitOfMeasure: 'BTL',
      sellingPrice: 4.80,
      currency: 'USD',
      onlineDescription: 'Cooking Oil'
    }
  ];

  beforeEach(() => {
    mockHttp = {
      get: vi.fn()
    };
    mockQuotationService = {
      submitQuotationRequest: vi.fn().mockReturnValue(of({ succeeded: true, data: { quotationNumber: 'SQ-2026-0001' } }))
    };
    mockAddressService = {
      getAddresses: vi.fn().mockReturnValue(of([]))
    };
    mockCatalogueService = {
      getPublicCatalogue: vi.fn().mockReturnValue(of(mockProducts))
    };
    mockTenantContext = {
      currentTenant: vi.fn().mockReturnValue({
        tenantId: 'tenant-111',
        name: 'Vertexadmin (Pvt) Ltd'
      })
    };
    mockAuthService = {
      tenantId: vi.fn().mockReturnValue('tenant-111')
    };
    mockRouter = {
      navigate: vi.fn()
    };
  });

  function createComponent(): CustomerQuotationRequestComponent {
    const injector = Injector.create({
      providers: [
        { provide: FormBuilder, useClass: FormBuilder },
        { provide: Router, useValue: mockRouter },
        { provide: HttpClient, useValue: mockHttp },
        { provide: CustomerQuotationService, useValue: mockQuotationService },
        { provide: CustomerAddressService, useValue: mockAddressService },
        { provide: EcommerceCatalogueService, useValue: mockCatalogueService },
        { provide: TenantContextService, useValue: mockTenantContext },
        { provide: AuthService, useValue: mockAuthService }
      ]
    });

    return runInInjectionContext(injector, () => new CustomerQuotationRequestComponent());
  }

  it('loads products successfully when profile returns selling company', () => {
    mockHttp.get.mockReturnValue(of({
      succeeded: true,
      data: {
        customer: { customerName: 'Acme Lanka', customerCode: 'CUST-001', currencyCode: 'USD' },
        availableSellingCompanies: [
          { companyId: 'comp-999', companyName: 'Vertexadmin (Pvt) Ltd', baseCurrencyCode: 'USD' }
        ]
      }
    }));

    component = createComponent();
    component.ngOnInit();

    expect(component.customerName()).toBe('Acme Lanka');
    expect(component.sellingCompanyName()).toBe('Vertexadmin (Pvt) Ltd');
    expect(component.sellingCompanyId()).toBe('comp-999');
    expect(mockCatalogueService.getPublicCatalogue).toHaveBeenCalledWith('comp-999');
    expect(component.catalogueProducts().length).toBe(2);
    expect(component.catalogueProducts()[0].productCode).toBe('RET-001');
  });

  it('falls back to tenant ID and loads products if profile request fails', () => {
    mockHttp.get.mockReturnValue(throwError(() => new Error('Forbidden')));

    component = createComponent();
    component.ngOnInit();

    expect(mockCatalogueService.getPublicCatalogue).toHaveBeenCalledWith('tenant-111');
    expect(component.catalogueProducts().length).toBe(2);
    expect(component.sellingCompanyName()).toBe('Vertexadmin (Pvt) Ltd');
  });

  it('populates line details when product is selected in dropdown', () => {
    mockHttp.get.mockReturnValue(of({
      succeeded: true,
      data: {
        customer: { customerName: 'Acme Lanka', customerCode: 'CUST-001' },
        availableSellingCompanies: [{ companyId: 'comp-999', companyName: 'Vertexadmin' }]
      }
    }));

    component = createComponent();
    component.ngOnInit();

    // Select first product
    component.onProductSelected(0, 'prod-001');

    const line = component.lines()[0];
    expect(line.productId).toBe('prod-001');
    expect(line.productCode).toBe('RET-001');
    expect(line.productName).toBe('Samba Rice 5kg Pack');
    expect(line.unitOfMeasure).toBe('BAG');
    expect(line.targetUnitPrice).toBe(12.50);
    expect(line.targetLineTotal).toBe(12.50);
  });
});
