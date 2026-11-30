export interface CustomerOrderSummaryDto {
  orderId: string;
  orderNumber: string;
  orderDate: string;
  deliveryDate?: string;
  status: string;
  currency: string;
  subTotal: number;
  discountAmount: number;
  taxAmount: number;
  totalAmount: number;
  deliveryAddressSnapshot?: string;
  itemCount: number;
  latestShipmentStatus?: string;
  trackingNumber?: string;
}

export interface CustomerDashboardDto {
  totalOrdersCount: number;
  activeOrdersCount: number;
  pendingQuotesCount: number;
  dispatchedShipmentsCount: number;
  recentOrders: CustomerOrderSummaryDto[];
  alerts: string[];
}
