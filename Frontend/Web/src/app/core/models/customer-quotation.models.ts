export enum CustomerSalesQuotationStatus {
  Draft = 1,
  Submitted = 2,
  Confirmed = 3,
  RejectedInternal = 4,
  Sent = 5,
  Accepted = 6,
  DeclinedByCustomer = 7,
  Converted = 8,
  Superseded = 9,
  Cancelled = 10
}

export function getCustomerQuotationStatusLabel(status: number, quotation?: CustomerSalesQuotationDto): string {
  if (quotation?.customerStatus) {
    return quotation.customerStatus;
  }

  // Fallback to quotation document type and linked commercial quotation
  if (quotation && Number(quotation.documentType) === 2) {
    if (quotation.status === CustomerSalesQuotationStatus.Cancelled) {
      return 'Cancelled';
    }
    if (quotation.linkedCommercialQuotationId) {
      if (quotation.linkedCommercialQuotationStatus === CustomerSalesQuotationStatus.Converted || quotation.convertedSalesOrderNumber) {
        return 'Ordered';
      }
      if (quotation.linkedCommercialQuotationStatus === CustomerSalesQuotationStatus.Accepted) {
        return 'Proposal Accepted';
      }
      if (quotation.linkedCommercialQuotationStatus === CustomerSalesQuotationStatus.DeclinedByCustomer || quotation.linkedCommercialQuotationStatus === CustomerSalesQuotationStatus.RejectedInternal) {
        return 'Proposal Declined';
      }
      return 'Proposal Issued';
    }
    if (quotation.status === CustomerSalesQuotationStatus.Draft) {
      return 'Draft Request';
    }
    return 'Under Commercial Review';
  }

  switch (status) {
    case CustomerSalesQuotationStatus.Draft:
      return 'Draft Request';
    case CustomerSalesQuotationStatus.Submitted:
      return 'Under Commercial Review';
    case CustomerSalesQuotationStatus.Confirmed:
      return 'Proposal Approved';
    case CustomerSalesQuotationStatus.RejectedInternal:
      return 'Declined by Supplier';
    case CustomerSalesQuotationStatus.Sent:
      return 'Formal Proposal Issued';
    case CustomerSalesQuotationStatus.Accepted:
      return 'Accepted';
    case CustomerSalesQuotationStatus.DeclinedByCustomer:
      return 'Rejected';
    case CustomerSalesQuotationStatus.Converted:
      return 'Converted to Sales Order';
    case CustomerSalesQuotationStatus.Superseded:
      return 'Superseded by Revision';
    case CustomerSalesQuotationStatus.Cancelled:
      return 'Cancelled';
    default:
      return 'Pending Review';
  }
}

export function getCustomerQuotationStatusSeverity(status: number, quotation?: CustomerSalesQuotationDto): 'active' | 'warning' | 'info' | 'success' | 'danger' {
  const label = getCustomerQuotationStatusLabel(status, quotation).toLowerCase();
  if (label.includes('ordered') || label.includes('accepted') || label.includes('converted')) {
    return 'success';
  }
  if (label.includes('declined') || label.includes('rejected') || label.includes('cancelled')) {
    return 'danger';
  }
  if (label.includes('proposal issued') || label.includes('proposal approved') || label.includes('formal proposal')) {
    return 'active';
  }
  if (label.includes('review') || label.includes('submitted')) {
    return 'warning';
  }
  return 'info';
}

export interface CustomerQuotationItemDto {
  id: string;
  salesQuotationId: string;
  productId: string;
  productCode?: string;
  productName?: string;
  unitOfMeasureId?: string | null;
  unitOfMeasureCode?: string | null;
  quantity: number;
  unitPrice: number;
  discountRate: number;
  discountAmount: number;
  taxCodeId?: string | null;
  taxCodeName?: string | null;
  taxRate: number;
  taxAmount: number;
  subTotal: number;
  lineTotal: number;
  isTaxInclusive: boolean;
  notes?: string | null;
  isActive: boolean;
}

export interface CustomerSalesQuotationDto {
  id: string;
  tenantId: string;
  companyId: string;
  branchId: string;
  customerId: string;
  customerName?: string;
  customerCode?: string;
  customerContactId?: string | null;
  contactPersonName?: string | null;
  quotationNumber: string;
  revisionNumber: number;
  documentType: number;
  quotationDate: string;
  validUntilDateUtc: string;
  isExpired: boolean;
  daysUntilExpiry: number;
  deliveryDate?: string | null;
  currency: string;
  paymentTerms?: string | null;
  deliveryTerms?: string | null;
  status: CustomerSalesQuotationStatus;
  subTotal: number;
  discountAmount: number;
  taxAmount: number;
  totalAmount: number;
  notes?: string | null;
  customerRemarks?: string | null;
  deliveryAddressId?: string | null;
  deliveryAddressSnapshot?: string | null;
  sentAtUtc?: string | null;
  acceptedAtUtc?: string | null;
  declinedAtUtc?: string | null;
  declinedRemarks?: string | null;
  convertedSalesOrderId?: string | null;
  convertedAtUtc?: string | null;
  linkedCustomerRequestId?: string | null;
  linkedCustomerRequestNumber?: string | null;
  linkedCommercialQuotationId?: string | null;
  linkedCommercialQuotationNumber?: string | null;
  linkedCommercialQuotationStatus?: CustomerSalesQuotationStatus | number | null;
  convertedSalesOrderNumber?: string | null;
  requestReviewStatus?: string | null;
  customerStatus?: string | null;
  items: CustomerQuotationItemDto[];
}

export interface CreateCustomerQuotationItemRequest {
  productId: string;
  unitOfMeasureId?: string | null;
  quantity: number;
  unitPrice: number;
  discountRate?: number;
  taxCodeId?: string | null;
  taxRate?: number;
  isTaxInclusive?: boolean;
  notes?: string | null;
}

export interface CreateCustomerQuotationRequest {
  customerId?: string;
  customerContactId?: string | null;
  customerRemarks?: string | null;
  requiredDeliveryDate?: string | null;
  currency: string;
  deliveryAddressId?: string | null;
  deliveryAddressSnapshot?: string | null;
  customerReference?: string | null;
  deliveryInstructions?: string | null;
  projectReference?: string | null;
  idempotencyKey?: string | null;
  isDraft: boolean;
  items: CreateCustomerQuotationItemRequest[];
}

export interface AcceptQuotationRequest {
  deliveryAddressId?: string | null;
  customerRemarks?: string | null;
  idempotencyKey?: string | null;
}

export interface DeclineQuotationRequest {
  remarks: string;
}

