import { Component, signal, inject, OnInit, computed } from '@angular/core';
import { CommonModule } from '@angular/common';
import { RouterLink } from '@angular/router';
import { ButtonModule } from 'primeng/button';
import { PageHeaderComponent } from '../../../../shared/components/page-header/page-header.component';
import { StatusBadgeComponent } from '../../../../shared/components/status-badge/status-badge.component';
import { AuthService } from '../../../../core/auth/auth.service';
import { TenantProvisioningService } from '../../../../core/services/tenant-provisioning.service';
import {
  ProvisioningMetrics,
  TenantDirectoryRecord
} from '../../../../core/models/tenant-provisioning.model';

interface PlatformMetric {
  title: string;
  value: string;
  change: string;
  isPositive: boolean;
  icon: string;
  badgeText: string;
}

interface TokenClaims {
  algorithm: string | null;
  issuer: string | null;
  audience: string | null;
}

const UNAVAILABLE = 'Unavailable';
const LOADING = 'Loading…';

@Component({
  selector: 'app-platform-admin-dashboard',
  standalone: true,
  imports: [CommonModule, RouterLink, ButtonModule, PageHeaderComponent, StatusBadgeComponent],
  templateUrl: './platform-admin-dashboard.component.html',
  styleUrl: './platform-admin-dashboard.component.scss'
})
export class PlatformAdminDashboardComponent implements OnInit {
  readonly authService = inject(AuthService);
  private readonly provisioningService = inject(TenantProvisioningService);

  readonly metricsLoading = signal<boolean>(true);
  readonly tenantsLoading = signal<boolean>(true);
  readonly securityLoading = signal<boolean>(true);

  readonly provisioningMetrics = signal<ProvisioningMetrics | null>(null);
  readonly tenants = signal<TenantDirectoryRecord[]>([]);
  readonly tenantsAvailable = signal<boolean>(false);
  readonly securityMessage = signal<string | null>(null);
  readonly securityAvailable = signal<boolean>(false);

  /**
   * Verified runtime claims taken from the access token that the platform issued.
   * Values are only shown when they actually exist in the token.
   */
  readonly tokenClaims = computed<TokenClaims>(() => this.readTokenClaims(this.authService.token()));

  readonly roleContext = computed<string>(() => this.authService.roles().join(', ') || 'Not available');

  readonly securityOperational = computed<boolean>(() => {
    const message = (this.securityMessage() || '').toLowerCase();
    return this.securityAvailable() && message.includes('valid') && message.includes('passed');
  });

  readonly securityLabel = computed<string>(() => {
    if (this.securityLoading()) return 'Checking…';
    if (!this.securityAvailable()) return UNAVAILABLE;
    return this.securityOperational() ? 'Operational' : 'Degraded';
  });

  readonly securityBadgeStatus = computed<string>(() => {
    if (this.securityLoading()) return 'info';
    if (!this.securityAvailable()) return 'neutral';
    return this.securityOperational() ? 'active' : 'warning';
  });

  readonly securityDescription = computed<string>(() => {
    if (this.securityLoading()) return 'Checking platform security status…';
    if (!this.securityAvailable()) return 'Platform security status could not be verified.';
    return this.securityMessage()!;
  });

  /** Active tenants come from the live tenant directory, not the registration total. */
  readonly activeTenantCount = computed<number | null>(() => {
    if (!this.tenantsAvailable()) return null;
    return this.tenants().filter(tenant => tenant.isActive).length;
  });

  /** Distinct subscription plans currently held by tenants with an active subscription. */
  readonly activePlanCount = computed<number | null>(() => {
    if (!this.tenantsAvailable()) return null;

    const plans = new Set<string>();
    for (const tenant of this.tenants()) {
      if ((tenant.subscriptionStatus || '').toLowerCase() !== 'active') continue;
      const plan = (tenant.planName || tenant.planCode || '').trim();
      if (plan) plans.add(plan);
    }
    return plans.size;
  });

  readonly metrics = computed<PlatformMetric[]>(() => {
    const provisioned = this.provisioningMetrics();
    const metricsAvailable = !!provisioned?.isLive;
    const tenantsAvailable = this.tenantsAvailable();
    const claims = this.tokenClaims();
    const planCount = this.activePlanCount();

    return [
      {
        title: 'Active Tenants',
        value: this.formatNumber(this.tenantsLoading(), tenantsAvailable, this.activeTenantCount()),
        change: this.tenantsLoading()
          ? LOADING
          : (metricsAvailable ? `${provisioned?.totalRegistered ?? 0} registered` : UNAVAILABLE),
        isPositive: false,
        icon: 'pi pi-building',
        badgeText: this.tenantsLoading() ? LOADING : (tenantsAvailable ? 'Live' : UNAVAILABLE)
      },
      {
        title: 'Active Subscriptions',
        value: this.formatNumber(this.metricsLoading(), metricsAvailable, provisioned?.activeSubscriptions ?? null),
        change: this.metricsLoading()
          ? LOADING
          : (metricsAvailable && planCount !== null
            ? `${planCount} plan${planCount === 1 ? '' : 's'} in use`
            : UNAVAILABLE),
        isPositive: false,
        icon: 'pi pi-credit-card',
        badgeText: this.metricsLoading() ? LOADING : (metricsAvailable ? 'Live' : UNAVAILABLE)
      },
      {
        title: 'Auth & Key Vault',
        value: this.securityLoading() && !claims.algorithm ? 'Checking…' : (claims.algorithm || UNAVAILABLE),
        change: this.securityLabel(),
        isPositive: false,
        icon: 'pi pi-shield',
        badgeText: this.securityLoading()
          ? 'Checking…'
          : (!this.securityAvailable() ? UNAVAILABLE : (this.securityOperational() ? 'Verified' : 'Attention'))
      }
    ];
  });

  ngOnInit(): void {
    this.loadProvisioningMetrics();
    this.loadTenants();
    this.loadSecurityStatus();
  }

  private loadProvisioningMetrics(): void {
    this.metricsLoading.set(true);
    this.provisioningService.getProvisioningMetrics().subscribe({
      next: (metrics) => {
        this.provisioningMetrics.set(metrics ?? null);
        this.metricsLoading.set(false);
      },
      error: () => {
        this.provisioningMetrics.set(null);
        this.metricsLoading.set(false);
      }
    });
  }

  private loadTenants(): void {
    this.tenantsLoading.set(true);
    this.provisioningService.getTenantDirectory().subscribe({
      next: (tenants) => {
        this.tenants.set(tenants || []);
        this.tenantsAvailable.set(true);
        this.tenantsLoading.set(false);
      },
      error: () => {
        this.tenants.set([]);
        this.tenantsAvailable.set(false);
        this.tenantsLoading.set(false);
      }
    });
  }

  private loadSecurityStatus(): void {
    this.securityLoading.set(true);
    this.authService.getSecurityStatus().subscribe({
      next: (response) => {
        // The endpoint returns its result as a string and may report a failed key check
        // while the HTTP response itself is successful, so the message is the source of truth.
        const message = typeof response?.data === 'string' ? response.data.trim() : '';
        this.securityMessage.set(message || null);
        this.securityAvailable.set(!!message);
        this.securityLoading.set(false);
      },
      error: () => {
        this.securityMessage.set(null);
        this.securityAvailable.set(false);
        this.securityLoading.set(false);
      }
    });
  }

  private formatNumber(loading: boolean, available: boolean, value: number | null | undefined): string {
    if (loading) return LOADING;
    if (!available || value === null || value === undefined) return UNAVAILABLE;
    return value.toLocaleString();
  }

  private readTokenClaims(token: string | null): TokenClaims {
    if (!token) return { algorithm: null, issuer: null, audience: null };

    const [encodedHeader, encodedPayload] = token.split('.');
    const header = this.decodeBase64Url(encodedHeader);
    const payload = this.decodeBase64Url(encodedPayload);

    const algorithm = typeof header?.['alg'] === 'string' ? header['alg'] : null;
    const issuer = typeof payload?.['iss'] === 'string' ? payload['iss'] : null;

    const audienceClaim = payload?.['aud'];
    let audience: string | null = null;
    if (typeof audienceClaim === 'string') {
      audience = audienceClaim;
    } else if (Array.isArray(audienceClaim)) {
      const audiences = audienceClaim.filter((value): value is string => typeof value === 'string');
      audience = audiences.length ? audiences.join(', ') : null;
    }

    return { algorithm, issuer, audience };
  }

  private decodeBase64Url(part?: string): Record<string, unknown> | null {
    if (!part) return null;

    try {
      const base64 = part.replace(/-/g, '+').replace(/_/g, '/');
      const padded = base64.padEnd(Math.ceil(base64.length / 4) * 4, '=');
      const binary = atob(padded);
      const bytes = Uint8Array.from(binary, char => char.charCodeAt(0));
      return JSON.parse(new TextDecoder().decode(bytes)) as Record<string, unknown>;
    } catch {
      return null;
    }
  }
}
