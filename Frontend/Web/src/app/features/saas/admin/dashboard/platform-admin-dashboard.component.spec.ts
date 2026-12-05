import { describe, it, expect, beforeEach, vi } from 'vitest';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { signal } from '@angular/core';
import { of, Subject, throwError } from 'rxjs';
import { PlatformAdminDashboardComponent } from './platform-admin-dashboard.component';
import { AuthService } from '../../../../core/auth/auth.service';
import { TenantProvisioningService } from '../../../../core/services/tenant-provisioning.service';
import {
  ProvisioningMetrics,
  TenantDirectoryRecord
} from '../../../../core/models/tenant-provisioning.model';

function base64Url(value: Record<string, unknown>): string {
  return btoa(JSON.stringify(value))
    .replace(/\+/g, '-')
    .replace(/\//g, '_')
    .replace(/=+$/, '');
}

function buildToken(
  header: Record<string, unknown>,
  payload: Record<string, unknown>
): string {
  return `${base64Url(header)}.${base64Url(payload)}.signature`;
}

const operationalMessage = 'RSA private and public keys are valid and signature verification passed';

const liveMetrics: ProvisioningMetrics = {
  totalRegistered: 12,
  pending: 1,
  inProgress: 0,
  failed: 0,
  completed: 11,
  activeSubscriptions: 5,
  isLive: true
};

function buildTenant(overrides: Partial<TenantDirectoryRecord>): TenantDirectoryRecord {
  return {
    id: 'tenant-1',
    code: 'TEN-001',
    name: 'Tenant One',
    isActive: true,
    status: 'Completed',
    createdAt: '2026-01-01T00:00:00Z',
    subscriptionStatus: 'Active',
    storageMode: 'SharedDatabase',
    isProvisioned: true,
    configurationExists: true,
    companyEnabled: true,
    branchEnabled: true,
    tenantAdminUsernames: [],
    tenantAdminEmails: [],
    tenantAdminCount: 0,
    totalUserCount: 0,
    activeUserCount: 0,
    inactiveUserCount: 0,
    companyCount: 0,
    branchCount: 0,
    ...overrides
  };
}

const liveTenants: TenantDirectoryRecord[] = [
  buildTenant({ id: 'tenant-1', isActive: true, planName: 'Free Manufacturing', subscriptionStatus: 'Active' }),
  buildTenant({ id: 'tenant-2', isActive: true, planName: 'Dedicated', subscriptionStatus: 'Active' }),
  buildTenant({ id: 'tenant-3', isActive: false, planName: 'Dedicated', subscriptionStatus: 'Cancelled' })
];

describe('PlatformAdminDashboardComponent', () => {
  let component: PlatformAdminDashboardComponent;
  let fixture: ComponentFixture<PlatformAdminDashboardComponent>;

  let authServiceMock: {
    token: ReturnType<typeof signal<string | null>>;
    roles: ReturnType<typeof signal<string[]>>;
    getSecurityStatus: ReturnType<typeof vi.fn>;
  };

  let provisioningServiceMock: {
    getProvisioningMetrics: ReturnType<typeof vi.fn>;
    getTenantDirectory: ReturnType<typeof vi.fn>;
  };

  beforeEach(async () => {
    authServiceMock = {
      token: signal<string | null>(
        buildToken({ alg: 'RS256', typ: 'JWT' }, { iss: 'CSharpAuthServer', aud: 'ERP', sub: 'user-1' })
      ),
      roles: signal<string[]>(['Platform Admin']),
      getSecurityStatus: vi.fn().mockReturnValue(of({ succeeded: true, message: 'ok', data: operationalMessage }))
    };

    provisioningServiceMock = {
      getProvisioningMetrics: vi.fn().mockReturnValue(of(liveMetrics)),
      getTenantDirectory: vi.fn().mockReturnValue(of(liveTenants))
    };

    await TestBed.configureTestingModule({
      imports: [PlatformAdminDashboardComponent],
      providers: [
        provideRouter([]),
        { provide: AuthService, useValue: authServiceMock },
        { provide: TenantProvisioningService, useValue: provisioningServiceMock }
      ]
    }).compileComponents();

    fixture = TestBed.createComponent(PlatformAdminDashboardComponent);
    component = fixture.componentInstance;
  });

  it('should render live tenant, subscription and security data', () => {
    fixture.detectChanges();

    const metrics = component.metrics();
    expect(metrics.length).toBe(3);

    expect(metrics[0].title).toBe('Active Tenants');
    expect(metrics[0].value).toBe('2');
    expect(metrics[0].change).toBe('12 registered');
    expect(metrics[0].badgeText).toBe('Live');

    expect(metrics[1].title).toBe('Active Subscriptions');
    expect(metrics[1].value).toBe('5');
    expect(metrics[1].change).toBe('2 plans in use');

    expect(metrics[2].title).toBe('Auth & Key Vault');
    expect(metrics[2].value).toBe('RS256');
    expect(metrics[2].change).toBe('Operational');
    expect(metrics[2].badgeText).toBe('Verified');

    expect(component.tokenClaims().issuer).toBe('CSharpAuthServer');
    expect(component.tokenClaims().audience).toBe('ERP');
    expect(component.roleContext()).toBe('Platform Admin');

    const text = (fixture.nativeElement as HTMLElement).textContent ?? '';
    expect(text).toContain('12 registered');
    expect(text).not.toContain('24 Organizations');
    expect(text).not.toContain('+3 this month');
    expect(text).not.toContain('48,250');
    expect(text).not.toContain('Tier 1 Enterprise');
    expect(text).not.toContain('4096-bit');
  });

  it('should keep active tenant and subscription figures distinct', () => {
    fixture.detectChanges();

    // 12 registered but only 2 active tenants; 5 active subscriptions.
    expect(component.provisioningMetrics()?.totalRegistered).toBe(12);
    expect(component.activeTenantCount()).toBe(2);
    expect(component.metrics()[0].value).toBe('2');
    expect(component.metrics()[1].value).toBe('5');
  });

  it('should render genuine zero values as zero rather than unavailable', () => {
    provisioningServiceMock.getProvisioningMetrics.mockReturnValue(
      of({ ...liveMetrics, totalRegistered: 0, activeSubscriptions: 0, completed: 0, pending: 0 })
    );
    provisioningServiceMock.getTenantDirectory.mockReturnValue(of([]));

    fixture.detectChanges();

    expect(component.metrics()[0].value).toBe('0');
    expect(component.metrics()[0].change).toBe('0 registered');
    expect(component.metrics()[1].value).toBe('0');
    expect(component.metrics()[1].change).toBe('0 plans in use');
  });

  it('should show unavailable values and no fabricated numbers when APIs fail', () => {
    provisioningServiceMock.getProvisioningMetrics.mockReturnValue(
      of({ pending: null, inProgress: null, failed: null, completed: null, isLive: false })
    );
    provisioningServiceMock.getTenantDirectory.mockReturnValue(throwError(() => new Error('network error')));
    authServiceMock.getSecurityStatus.mockReturnValue(throwError(() => new Error('network error')));

    fixture.detectChanges();

    const metrics = component.metrics();
    expect(metrics[0].value).toBe('Unavailable');
    expect(metrics[0].change).toBe('Unavailable');
    expect(metrics[0].badgeText).toBe('Unavailable');
    expect(metrics[1].value).toBe('Unavailable');
    expect(metrics[1].change).toBe('Unavailable');
    expect(metrics[2].change).toBe('Unavailable');
    expect(metrics[2].badgeText).toBe('Unavailable');
    expect(component.securityLabel()).toBe('Unavailable');
    expect(component.securityBadgeStatus()).toBe('neutral');

    const text = (fixture.nativeElement as HTMLElement).textContent ?? '';
    expect(text).not.toContain('24 Organizations');
    expect(text).not.toContain('$48,250');
  });

  it('should not report operational when the security key check fails', () => {
    authServiceMock.getSecurityStatus.mockReturnValue(
      of({ succeeded: true, message: 'ok', data: 'RSA private key not found' })
    );

    fixture.detectChanges();

    expect(component.securityLabel()).toBe('Degraded');
    expect(component.securityBadgeStatus()).toBe('warning');
    expect(component.metrics()[2].badgeText).toBe('Attention');

    const text = (fixture.nativeElement as HTMLElement).textContent ?? '';
    expect(text).toContain('RSA private key not found');
  });

  it('should not fabricate token claims when the token or claims are missing', () => {
    authServiceMock.token.set(null);
    authServiceMock.roles.set([]);
    authServiceMock.getSecurityStatus.mockReturnValue(of({ succeeded: true, message: '', data: '' }));

    fixture.detectChanges();

    expect(component.tokenClaims()).toEqual({ algorithm: null, issuer: null, audience: null });
    expect(component.roleContext()).toBe('Not available');
    expect(component.metrics()[2].value).toBe('Unavailable');

    const text = (fixture.nativeElement as HTMLElement).textContent ?? '';
    expect(text).toContain('Not available');
  });

  it('should treat a malformed token as unavailable instead of throwing', () => {
    authServiceMock.token.set('not-a-valid-jwt');

    fixture.detectChanges();

    expect(component.tokenClaims()).toEqual({ algorithm: null, issuer: null, audience: null });
    expect(component.metrics()[2].value).toBe('Unavailable');
  });

  it('should show loading labels while data requests are pending', () => {
    provisioningServiceMock.getProvisioningMetrics.mockReturnValue(new Subject<ProvisioningMetrics>());
    provisioningServiceMock.getTenantDirectory.mockReturnValue(new Subject<TenantDirectoryRecord[]>());
    authServiceMock.getSecurityStatus.mockReturnValue(new Subject());

    fixture.detectChanges();

    const metrics = component.metrics();
    expect(metrics[0].value).toBe('Loading…');
    expect(metrics[1].value).toBe('Loading…');
    expect(component.securityLabel()).toBe('Checking…');
  });

  it('should preserve the existing navigation entry points', () => {
    fixture.detectChanges();

    const links = (fixture.nativeElement as HTMLElement).querySelectorAll('.foundation-link-item');
    expect(links.length).toBe(7);
  });
});
