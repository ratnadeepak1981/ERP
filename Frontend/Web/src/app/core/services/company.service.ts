import { Injectable, inject } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { Observable, map, catchError, throwError } from 'rxjs';
import { buildApiUrl } from '../utils/api-url.util';
import { ApiResponse } from '../models/auth.models';
import { Company, Branch } from '../models/scope.models';

@Injectable({
  providedIn: 'root'
})
export class CompanyService {
  private readonly http = inject(HttpClient);
  getCompanies(): Observable<Company[]> {
    return this.http
      .get<ApiResponse<Company[] | { items: Company[] }>>(buildApiUrl('/companies'))
      .pipe(
        map(res => {
          let list: Company[] = [];
          if (res?.data) {
            if (Array.isArray(res.data)) {
              list = res.data;
            } else if ((res.data as any).items) {
              list = (res.data as any).items;
            }
          }
          // Return what the backend provides. Do NOT fall back to localStorage
          // on a successful response (even empty): stale localStorage entries
          // have fake IDs that cause every scope-gated API call to return 403.
          return list;
        }),
        catchError((err) => {
          return throwError(() => err);
        })
      );
  }

  getCompany(companyId: string): Observable<Company | null> {
    return this.http
      .get<ApiResponse<Company>>(buildApiUrl(`/companies/${companyId}`))
      .pipe(
        map(res => res?.data ?? null),
        catchError(err => throwError(() => err))
      );
  }

  getBranches(companyId: string): Observable<Branch[]> {
    return this.http
      .get<ApiResponse<Branch[] | { items: Branch[] }>>(buildApiUrl(`/companies/${companyId}/branches`))
      .pipe(
        map(res => {
          let list: Branch[] = [];
          if (res?.data) {
            if (Array.isArray(res.data)) {
              list = res.data;
            } else if ((res.data as any).items) {
              list = (res.data as any).items;
            }
          }
          return list;
        }),
        catchError((err) => {
          return throwError(() => err);
        })
      );
  }

  getBranch(companyId: string, branchId: string): Observable<Branch | null> {
    return this.http
      .get<ApiResponse<Branch>>(buildApiUrl(`/companies/${companyId}/branches/${branchId}`))
      .pipe(
        map(res => res?.data ?? null),
        catchError(err => throwError(() => err))
      );
  }

  createCompany(dto: { name: string; code: string; currency?: string; baseCurrencyId: string }): Observable<Company> {
    return this.http.post<ApiResponse<Company>>(buildApiUrl('/companies'), {
      name: dto.name.trim(),
      code: dto.code.trim().toUpperCase(),
      baseCurrencyId: dto.baseCurrencyId
    }).pipe(
      map(res => res.data),
      catchError(err => throwError(() => err))
    );
  }

  createBranch(companyId: string, dto: { name: string; code: string }): Observable<Branch> {
    return this.http.post<ApiResponse<Branch>>(buildApiUrl(`/companies/${companyId}/branches`), {
      name: dto.name.trim(),
      code: dto.code.trim().toUpperCase()
    }).pipe(
      map(res => res.data),
      catchError(err => throwError(() => err))
    );
  }

}
