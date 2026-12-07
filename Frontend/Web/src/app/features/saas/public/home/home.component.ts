import { Component, inject, signal, computed, OnInit } from '@angular/core';
import { CommonModule } from '@angular/common';
import { Router, RouterLink } from '@angular/router';
import { ButtonModule } from 'primeng/button';
import { CardModule } from 'primeng/card';
import { PublicNavService } from '../../../../core/services/public-nav.service';
import { TenantContextService } from '../../../../core/services/tenant-context.service';
import { EcommerceCatalogueService } from '../../../../core/services/ecommerce-catalogue.service';
import { PublicEcommerceProductDto, ProductCategorySummary } from '../../../../core/models/ecommerce-catalogue.models';
import { StatusBadgeComponent } from '../../../../shared/components/status-badge/status-badge.component';
import { EmptyStateComponent } from '../../../../shared/components/empty-state/empty-state.component';

export interface PlatformCapability {
  icon: string;
  title: string;
  description: string;
}

export interface MilestoneMetric {
  value: string;
  label: string;
}

@Component({
  selector: 'app-home',
  standalone: true,
  imports: [CommonModule, RouterLink, ButtonModule, CardModule, StatusBadgeComponent, EmptyStateComponent],
  templateUrl: './home.component.html',
  styleUrl: './home.component.scss'
})
export class HomeComponent implements OnInit {
  readonly navService = inject(PublicNavService);
  readonly tenantContext = inject(TenantContextService);
  private readonly catalogueService = inject(EcommerceCatalogueService);
  private readonly router = inject(Router);

  readonly featuredProducts = signal<PublicEcommerceProductDto[]>([]);
  readonly productsLoading = signal<boolean>(false);

  readonly tenantName = computed(() => {
    const tenant = this.tenantContext.currentTenant();
    return tenant?.name || this.tenantContext.subdomain() || 'Enterprise Organization';
  });

  readonly tenantIndustry = computed(() => {
    return this.tenantContext.currentTenant()?.industryType || 'Enterprise Operations';
  });

  readonly tenantStructure = computed(() => {
    return this.tenantContext.currentTenant()?.companyStructure || 'Single Company';
  });

  readonly tenantSubdomain = computed(() => {
    return this.tenantContext.subdomain() || '';
  });

  readonly eCommerceEnabled = computed(() => {
    return !!this.tenantContext.currentTenant()?.eCommerceEnabled;
  });

  readonly tenantDescription = computed(() => {
    const name = this.tenantName();
    return `Welcome to the commercial portal for ${name}. Browse the published product catalogue or contact the organization for commercial enquiries.`;
  });

  readonly milestones = computed<MilestoneMetric[]>(() => {
    const list: MilestoneMetric[] = [];
    const tenant = this.tenantContext.currentTenant();
    if (tenant?.companyStructure) {
      list.push({ value: tenant.companyStructure, label: 'Organization Structure' });
    }
    if (tenant?.industryType) {
      list.push({ value: tenant.industryType, label: 'Industry Sector' });
    }
    if (list.length === 0) {
      list.push({ value: 'Not configured', label: 'Organization Profile' });
    }
    return list;
  });

  readonly categories = computed<ProductCategorySummary[]>(() => {
    const prods = this.featuredProducts();
    if (prods.length > 0) {
      const map = new Map<string, { name: string; count: number }>();
      for (const p of prods) {
        const catName = p.categoryName || 'General Components';
        const existing = map.get(catName);
        if (existing) {
          existing.count++;
        } else {
          map.set(catName, { name: catName, count: 1 });
        }
      }
      return Array.from(map.entries()).map(([name, data], idx) => ({
        id: `cat-${idx + 1}`,
        name: data.name,
        description: `${data.count} items in category`,
        icon: this.getCategoryIcon(data.name),
        itemCount: data.count
      }));
    }

    // No published catalogue data: do not invent tenant product categories.
    return [];
  });

  readonly capabilities: PlatformCapability[] = [
    {
      icon: 'pi pi-shopping-cart',
      title: 'Procurement & Purchasing',
      description: 'Manage purchase requisitions, supplier information, purchasing workflows and approvals.'
    },
    {
      icon: 'pi pi-box',
      title: 'Inventory & Warehousing',
      description: 'Track stock across multiple warehouses and locations, with inventory valuation and stock movement visibility.'
    },
    {
      icon: 'pi pi-send',
      title: 'Sales & Order Fulfillment',
      description: 'Manage the sales lifecycle, from customer orders to dispatch and delivery tracking.'
    },
    {
      icon: 'pi pi-sitemap',
      title: 'Business Operations',
      description: 'Connect business processes, company structures and branch operations through a unified platform.'
    },
    {
      icon: 'pi pi-chart-line',
      title: 'AI Business Intelligence',
      description: 'Gain insights into purchasing, inventory, sales performance, demand patterns and business impact.'
    }
  ];

  ngOnInit(): void {
    if (this.tenantContext.isTenantDomain()) {
      this.loadFeaturedProducts();
    }
  }

  loadFeaturedProducts(): void {
    const tenantId = this.tenantContext.currentTenant()?.tenantId;
    if (!tenantId) {
      return;
    }

    this.productsLoading.set(true);
    this.catalogueService.getPublicCatalogue(tenantId).subscribe({
      next: (products) => {
        this.productsLoading.set(false);
        this.featuredProducts.set(products || []);
      },
      error: () => {
        this.productsLoading.set(false);
        this.featuredProducts.set([]);
      }
    });
  }

  scrollToSection(sectionId: string, event?: Event): void {
    if (event) {
      event.preventDefault();
    }
    if (sectionId === 'home') {
      window.scrollTo({ top: 0, behavior: 'smooth' });
      return;
    }
    const element = document.getElementById(sectionId);
    if (element) {
      element.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }
  }

  switchToDirectory(): void {
    this.navService.setActiveTab('directory');
  }

  switchToPlatform(): void {
    this.navService.setActiveTab('platform');
  }

  private getCategoryIcon(name: string): string {
    const lower = name.toLowerCase();
    if (lower.includes('machin') || lower.includes('cnc') || lower.includes('part') || lower.includes('metal')) return 'pi pi-cog';
    if (lower.includes('hydraul') || lower.includes('valve') || lower.includes('flow')) return 'pi pi-wrench';
    if (lower.includes('fastener') || lower.includes('bolt') || lower.includes('hardware')) return 'pi pi-box';
    if (lower.includes('electr') || lower.includes('control') || lower.includes('sensor')) return 'pi pi-sliders-h';
    if (lower.includes('chemical') || lower.includes('fluid') || lower.includes('oil')) return 'pi pi-filter';
    if (lower.includes('packag') || lower.includes('box')) return 'pi pi-inbox';
    return 'pi pi-tag';
  }
}
