import { Injectable, inject } from '@angular/core';
import { HttpClient, HttpParams } from '@angular/common/http';
import { Observable, map, of, catchError } from 'rxjs';
import { buildApiUrl } from '../utils/api-url.util';
import { ApiResponse } from '../models/auth.models';
import { CustomerOrderSummaryDto, CustomerDashboardDto } from '../models/customer-order.models';

@Injectable({
  providedIn: 'root'
})
export class CustomerOrderService {
  private readonly http = inject(HttpClient);

  /**
   * Retrieves all orders belonging to the authenticated customer account.
   */
  getOrders(sellingCompanyId?: string, status?: number): Observable<CustomerOrderSummaryDto[]> {
    let params = new HttpParams();
    if (sellingCompanyId) {
      params = params.set('sellingCompanyId', sellingCompanyId);
    }
    if (status !== undefined && status !== null) {
      params = params.set('status', status.toString());
    }

    return this.http
      .get<ApiResponse<CustomerOrderSummaryDto[]>>(buildApiUrl('/portal/customer/orders'), { params })
      .pipe(
        map(res => res?.data || []),
        catchError(() => of([]))
      );
  }

  /**
   * Retrieves aggregated dashboard KPI counts, alerts, and recent orders for the authenticated customer.
   */
  getDashboard(sellingCompanyId?: string): Observable<CustomerDashboardDto | null> {
    let params = new HttpParams();
    if (sellingCompanyId) {
      params = params.set('sellingCompanyId', sellingCompanyId);
    }

    return this.http
      .get<ApiResponse<CustomerDashboardDto>>(buildApiUrl('/portal/customer/dashboard'), { params })
      .pipe(
        map(res => res?.data || null),
        catchError(() => of(null))
      );
  }
}
