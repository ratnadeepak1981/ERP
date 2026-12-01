using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Domain.Features.MasterData.Product;
using Domain.Features.Procurement.PurchaseOrder;
using Domain.Features.Procurement.PurchaseRequisition;
using Domain.Features.Sales.SalesOrder;
using Domain.Features.Sales.Shipment;
using Domain.Infrastructure.Persistence;
using ERP.Domain.Features.Inventory;
using ERP.Domain.Features.MasterData.Warehouse;
using ERP.Infrastructure.Persistence.Auditing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ERP.Application.Features.Inventory.Replenishment;

public class InventoryReplenishmentEngine : IInventoryReplenishmentEngine
{
    private readonly DomainDbContext _context;
    private readonly IPurchaseRequisitionService _purchaseRequisitionService;
    private readonly ILogger<InventoryReplenishmentEngine>? _logger;

    public InventoryReplenishmentEngine(
        DomainDbContext context,
        IPurchaseRequisitionService purchaseRequisitionService,
        ILogger<InventoryReplenishmentEngine>? logger = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _purchaseRequisitionService = purchaseRequisitionService ?? throw new ArgumentNullException(nameof(purchaseRequisitionService));
        _logger = logger;
    }

    public async Task<ReplenishmentAssessmentResult> AssessStockAsync(
        Guid tenantId,
        Guid companyId,
        Guid branchId,
        ReplenishmentAssessmentRequest request,
        Guid? actorUserId = null,
        string? actorUserName = null)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (tenantId == Guid.Empty) throw new ArgumentException("TenantId is required.", nameof(tenantId));
        if (companyId == Guid.Empty) throw new ArgumentException("CompanyId is required.", nameof(companyId));
        if (branchId == Guid.Empty) throw new ArgumentException("BranchId is required.", nameof(branchId));
        if (request.WarehouseId == Guid.Empty) throw new ArgumentException("WarehouseId is required.", nameof(request.WarehouseId));

        Warehouse? warehouse = null;
        try
        {
            var effectiveDate = (request.AsOfDate ?? DateTime.UtcNow).Date;

            // 1. Verify target warehouse ownership and company boundary
            warehouse = await _context.Warehouses
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.TenantId == tenantId && w.WarehouseId == request.WarehouseId && w.IsActive);

            if (warehouse == null)
            {
                throw new KeyNotFoundException($"Warehouse '{request.WarehouseId}' was not found, is inactive, or does not belong to this tenant.");
            }

            if (warehouse.CompanyId.HasValue && warehouse.CompanyId.Value != companyId)
            {
                throw new InvalidOperationException(
                    $"Warehouse '{warehouse.WarehouseCode}' belongs to company '{warehouse.CompanyId.Value}', not authorized company '{companyId}'.");
            }

        var result = new ReplenishmentAssessmentResult
        {
            TenantId = tenantId,
            CompanyId = companyId,
            BranchId = branchId,
            WarehouseId = warehouse.WarehouseId,
            WarehouseCode = warehouse.WarehouseCode,
            WarehouseName = warehouse.WarehouseName,
            AssessedAt = DateTime.UtcNow,
            Method = request.Method
        };

        var method = request.Method ?? ReplenishmentAssessmentMethod.Manual;

        List<Guid> targetProductIds = new();
        Dictionary<Guid, (decimal ConfirmedQty, decimal DispatchedQty, decimal DemandQty, Guid? UomId)> demandByProduct = new();
        List<Guid> relevantSalesOrderIds = new();

        if (method == ReplenishmentAssessmentMethod.ConfirmedSalesOrder)
        {
            if (request.SalesOrderId.HasValue && request.SalesOrderId.Value != Guid.Empty)
            {
                var so = await _context.SalesOrders
                    .Include(s => s.Items)
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.TenantId == tenantId && s.Id == request.SalesOrderId.Value && s.IsActive);

                if (so == null)
                {
                    throw new KeyNotFoundException($"Sales Order '{request.SalesOrderId.Value}' was not found, is inactive, or does not belong to this tenant.");
                }

                if (so.CompanyId != companyId)
                {
                    throw new InvalidOperationException(
                        $"Sales Order '{so.OrderNumber}' belongs to company '{so.CompanyId}', not authorized company '{companyId}'.");
                }

                if (warehouse.BranchId.HasValue && so.BranchId != warehouse.BranchId.Value)
                {
                    throw new InvalidOperationException(
                        $"Sales Order '{so.OrderNumber}' belongs to branch '{so.BranchId}', which does not match warehouse branch '{warehouse.BranchId.Value}'.");
                }

                if (so.Status != SalesOrderStatus.Confirmed)
                {
                    throw new InvalidOperationException(
                        $"Sales Order '{so.OrderNumber}' is in status '{so.Status}'. Only Confirmed orders can be assessed for replenishment demand.");
                }

                relevantSalesOrderIds.Add(so.Id);

                var completedShipmentItems = await _context.SalesShipments
                    .AsNoTracking()
                    .Where(s => s.TenantId == tenantId
                             && s.SalesOrderId == so.Id
                             && (s.Status == SalesShipmentStatus.Dispatched || s.Status == SalesShipmentStatus.Delivered)
                             && s.IsActive)
                    .SelectMany(s => s.Items.Where(i => i.IsActive), (s, item) => new { item.SalesOrderItemId, item.QuantityDispatched })
                    .ToListAsync();

                var dispatchedByLine = completedShipmentItems
                    .GroupBy(x => x.SalesOrderItemId)
                    .ToDictionary(g => g.Key, g => g.Sum(x => x.QuantityDispatched));

                foreach (var item in so.Items.Where(i => i.IsActive))
                {
                    dispatchedByLine.TryGetValue(item.Id, out decimal dispatched);
                    decimal remaining = Math.Max(0m, item.Quantity - dispatched);
                    if (demandByProduct.TryGetValue(item.ProductId, out var existing))
                    {
                        demandByProduct[item.ProductId] = (
                            existing.ConfirmedQty + item.Quantity,
                            existing.DispatchedQty + dispatched,
                            existing.DemandQty + remaining,
                            existing.UomId ?? item.UnitOfMeasureId);
                    }
                    else
                    {
                        demandByProduct[item.ProductId] = (item.Quantity, dispatched, remaining, item.UnitOfMeasureId);
                    }
                }

                targetProductIds = demandByProduct.Keys.ToList();
            }
            else
            {
                var soQuery = _context.SalesOrders
                    .Include(s => s.Items)
                    .AsNoTracking()
                    .Where(s => s.TenantId == tenantId
                             && s.CompanyId == companyId
                             && s.Status == SalesOrderStatus.Confirmed
                             && s.IsActive);

                if (warehouse.BranchId.HasValue)
                {
                    soQuery = soQuery.Where(s => s.BranchId == warehouse.BranchId.Value);
                }

                var confirmedOrders = await soQuery.ToListAsync();
                var confirmedOrderIds = confirmedOrders.Select(o => o.Id).ToList();
                relevantSalesOrderIds.AddRange(confirmedOrderIds);

                var completedShipmentItems = await _context.SalesShipments
                    .AsNoTracking()
                    .Where(s => s.TenantId == tenantId
                             && confirmedOrderIds.Contains(s.SalesOrderId)
                             && (s.Status == SalesShipmentStatus.Dispatched || s.Status == SalesShipmentStatus.Delivered)
                             && s.IsActive)
                    .SelectMany(s => s.Items.Where(i => i.IsActive), (s, item) => new { item.SalesOrderItemId, item.QuantityDispatched })
                    .ToListAsync();

                var dispatchedByLine = completedShipmentItems
                    .GroupBy(x => x.SalesOrderItemId)
                    .ToDictionary(g => g.Key, g => g.Sum(x => x.QuantityDispatched));

                var filterProductIds = request.Items != null && request.Items.Count > 0
                    ? request.Items.Select(i => i.ProductId).ToHashSet()
                    : null;

                foreach (var order in confirmedOrders)
                {
                    foreach (var item in order.Items.Where(i => i.IsActive))
                    {
                        if (filterProductIds != null && !filterProductIds.Contains(item.ProductId))
                        {
                            continue;
                        }

                        dispatchedByLine.TryGetValue(item.Id, out decimal dispatched);
                        decimal remaining = Math.Max(0m, item.Quantity - dispatched);
                        if (demandByProduct.TryGetValue(item.ProductId, out var existing))
                        {
                            demandByProduct[item.ProductId] = (
                                existing.ConfirmedQty + item.Quantity,
                                existing.DispatchedQty + dispatched,
                                existing.DemandQty + remaining,
                                existing.UomId ?? item.UnitOfMeasureId);
                        }
                        else
                        {
                            demandByProduct[item.ProductId] = (item.Quantity, dispatched, remaining, item.UnitOfMeasureId);
                        }
                    }
                }

                if (filterProductIds != null && filterProductIds.Count > 0)
                {
                    targetProductIds = filterProductIds.ToList();
                }
                else
                {
                    targetProductIds = demandByProduct.Keys.ToList();
                }
            }
        }
        else if (method == ReplenishmentAssessmentMethod.ReorderLevel
                 || method == ReplenishmentAssessmentMethod.MinimumStock
                 || method == ReplenishmentAssessmentMethod.MaximumStock)
        {
            if (request.Items != null && request.Items.Count > 0)
            {
                targetProductIds = request.Items.Select(i => i.ProductId).Distinct().ToList();
            }
            else
            {
                targetProductIds = await _context.Products
                    .AsNoTracking()
                    .Where(p => p.TenantId == tenantId && p.IsActive && p.ProductType != ProductType.Service)
                    .Select(p => p.ProductId)
                    .ToListAsync();
            }
        }
        else
        {
            // Manual method: evaluates request.Items
            if (request.Items == null || request.Items.Count == 0)
            {
                return result;
            }
            targetProductIds = request.Items.Select(i => i.ProductId).Distinct().ToList();
        }

        if (targetProductIds.Count == 0)
        {
            return result;
        }

        // 2. Query target products
        var products = await _context.Products
            .AsNoTracking()
            .Where(p => p.TenantId == tenantId && targetProductIds.Contains(p.ProductId) && p.IsActive)
            .ToDictionaryAsync(p => p.ProductId);

        if (request.Items != null && request.Items.Count > 0)
        {
            foreach (var reqItem in request.Items)
            {
                if (!products.ContainsKey(reqItem.ProductId))
                {
                    throw new KeyNotFoundException($"Product '{reqItem.ProductId}' was not found, is inactive, or does not belong to this tenant.");
                }
            }
        }

        // 3. Query inventory balances for warehouse and products
        var balances = await _context.InventoryBalances
            .AsNoTracking()
            .Where(b => b.TenantId == tenantId
                     && b.WarehouseId == warehouse.WarehouseId
                     && targetProductIds.Contains(b.ProductId))
            .ToListAsync();

        var balancesByProduct = balances
            .GroupBy(b => b.ProductId)
            .ToDictionary(g => g.Key, g => g.ToList());

        // 4. Batch expiry identification (inclusive <= effectiveDate)
        var batchTrackedProductIds = products.Values
            .Where(p => p.TrackingMode == TrackingMode.Batch || p.TrackingMode == TrackingMode.BatchAndSerial)
            .Select(p => p.ProductId)
            .ToList();

        Dictionary<(Guid ProductId, string BatchNumber), DateTime?> batchExpiryDict = new();
        if (batchTrackedProductIds.Count > 0)
        {
            var trackedBatches = await _context.ProductBatches
                .AsNoTracking()
                .Where(pb => pb.TenantId == tenantId
                          && batchTrackedProductIds.Contains(pb.ProductId)
                          && pb.IsActive)
                .Select(pb => new { pb.ProductId, pb.BatchNumber, pb.ExpiryDate })
                .ToListAsync();

            batchExpiryDict = trackedBatches
                .ToDictionary(b => (b.ProductId, b.BatchNumber), b => b.ExpiryDate);
        }

        // 5. Inbound supply from Approved POs strictly filtered by Tenant AND Company
        var approvedPoLines = await _context.PurchaseOrders
            .AsNoTracking()
            .Where(po => po.TenantId == tenantId
                      && po.CompanyId == companyId
                      && po.Status == PurchaseOrderStatus.Approved
                      && po.IsActive)
            .SelectMany(po => po.Items.Where(i => i.IsActive && i.Quantity > i.ReceivedQuantity), (po, item) => new
            {
                po.BranchId,
                item.ProductId,
                OutstandingQty = item.Quantity - item.ReceivedQuantity
            })
            .Where(x => targetProductIds.Contains(x.ProductId))
            .ToListAsync();

        // 6. Preferred supplier pricing for estimated unit price resolution
        var preferredPrices = await _context.SupplierProductPrices
            .AsNoTracking()
            .Where(s => s.TenantId == tenantId
                     && targetProductIds.Contains(s.ProductId)
                     && s.IsPreferred
                     && s.IsActive)
            .GroupBy(s => s.ProductId)
            .ToDictionaryAsync(g => g.Key, g => g.First().UnitPrice);

        // 7. Warehouse planning settings for planning methods
        Dictionary<Guid, ProductWarehouseSetting> warehouseSettingsDict = new();
        if (method == ReplenishmentAssessmentMethod.ReorderLevel
            || method == ReplenishmentAssessmentMethod.MinimumStock
            || method == ReplenishmentAssessmentMethod.MaximumStock)
        {
            var whSettings = await _context.ProductWarehouseSettings
                .AsNoTracking()
                .Where(pws => pws.TenantId == tenantId
                           && pws.WarehouseId == warehouse.WarehouseId
                           && targetProductIds.Contains(pws.ProductId)
                           && pws.IsActive)
                .ToListAsync();

            warehouseSettingsDict = whSettings.ToDictionary(s => s.ProductId);
        }

        // 8. Active Pending Purchase Requisitions for Confirmed Sales Order requirements
        Dictionary<Guid, (decimal PendingQty, Guid? PrId, string? PrNumber)> pendingPrByProduct = new();
        if (method == ReplenishmentAssessmentMethod.ConfirmedSalesOrder && relevantSalesOrderIds.Count > 0)
        {
            var activePrs = await _context.PurchaseRequisitions
                .Include(pr => pr.Items)
                .AsNoTracking()
                .Where(pr => pr.TenantId == tenantId
                          && pr.CompanyId == companyId
                          && pr.IsActive
                          && pr.Status != PurchaseRequisitionStatus.Cancelled
                          && pr.Notes != null)
                .ToListAsync();

            var matchingPrs = new List<PurchaseRequisition>();
            foreach (var pr in activePrs)
            {
                bool matches = false;
                foreach (var orderId in relevantSalesOrderIds)
                {
                    string idStr = orderId.ToString();
                    string idShort = orderId.ToString("N");
                    if (pr.Notes != null && (pr.Notes.Contains(idStr, StringComparison.OrdinalIgnoreCase) ||
                        pr.Notes.Contains(idShort, StringComparison.OrdinalIgnoreCase)))
                    {
                        matches = true;
                        break;
                    }
                }
                if (matches)
                {
                    matchingPrs.Add(pr);
                }
            }

            foreach (var pr in matchingPrs)
            {
                foreach (var prItem in pr.Items)
                {
                    if (pendingPrByProduct.TryGetValue(prItem.ProductId, out var existing))
                    {
                        pendingPrByProduct[prItem.ProductId] = (existing.PendingQty + prItem.Quantity, existing.PrId, existing.PrNumber);
                    }
                    else
                    {
                        pendingPrByProduct[prItem.ProductId] = (prItem.Quantity, pr.Id, pr.RequisitionNumber);
                    }
                }
            }
        }

        foreach (var productId in targetProductIds)
        {
            if (!products.TryGetValue(productId, out var product))
            {
                continue;
            }

            balancesByProduct.TryGetValue(product.ProductId, out var whBalances);
            whBalances ??= new List<InventoryBalance>();

            decimal totalOnHand = 0m;
            decimal totalAllocated = 0m;
            decimal totalQuarantine = 0m;
            decimal expiredQuantity = 0m;

            bool isBatch = product.TrackingMode == TrackingMode.Batch || product.TrackingMode == TrackingMode.BatchAndSerial;

            foreach (var b in whBalances)
            {
                totalOnHand += b.QuantityOnHand;
                totalAllocated += b.QuantityAllocated;
                totalQuarantine += b.QuantityQuarantine;

                if (isBatch && !string.IsNullOrWhiteSpace(b.BatchNumber) && b.QuantityOnHand > 0)
                {
                    if (batchExpiryDict.TryGetValue((product.ProductId, b.BatchNumber), out var expDate) && expDate.HasValue)
                    {
                        if (expDate.Value.Date <= effectiveDate)
                        {
                            expiredQuantity += b.QuantityOnHand;
                        }
                    }
                }
            }

            decimal eligibleOnHand = Math.Max(0m, totalOnHand - expiredQuantity);
            decimal uncommittedStock = Math.Max(0m, eligibleOnHand - totalAllocated - totalQuarantine);

            // Inbound supply: from maintained balance or PO lines
            decimal balanceOnOrder = whBalances.Sum(b => b.QuantityOnOrder);
            decimal poLineOutstanding;
            if (warehouse.BranchId.HasValue)
            {
                poLineOutstanding = approvedPoLines
                    .Where(x => x.ProductId == product.ProductId && x.BranchId == warehouse.BranchId.Value)
                    .Sum(x => x.OutstandingQty);
            }
            else
            {
                // If warehouse is company-wide without specific branch, consider company PO lines for the product
                poLineOutstanding = approvedPoLines
                    .Where(x => x.ProductId == product.ProductId)
                    .Sum(x => x.OutstandingQty);
            }

            decimal quantityOnOrder = Math.Max(balanceOnOrder, poLineOutstanding);
            decimal netAvailable = uncommittedStock + quantityOnOrder;
            decimal stockPosition = netAvailable; // Consistent across all planning methods

            decimal? estPrice = preferredPrices.TryGetValue(product.ProductId, out decimal prefPrice)
                ? prefPrice
                : (product.StandardCost > 0 ? product.StandardCost : null);

            decimal requiredQty = 0m;
            decimal shortage = 0m;
            bool hasShortage = false;
            bool isTriggered = false;
            decimal? reorderLevel = null;
            decimal? reorderQty = null;
            decimal? minStockLevel = null;
            decimal? maxStockLevel = null;
            string? calcDetails = null;
            string? warningMessage = null;
            Guid? uomId = product.UnitOfMeasureId;
            decimal confirmedSoQty = 0m;
            decimal dispatchedQty = 0m;
            decimal pendingPrQty = 0m;
            decimal additionalPrRequired = 0m;
            Guid? pendingPrId = null;
            string? pendingPrNumber = null;

            switch (method)
            {
                case ReplenishmentAssessmentMethod.ConfirmedSalesOrder:
                {
                    demandByProduct.TryGetValue(product.ProductId, out var dem);
                    confirmedSoQty = dem.ConfirmedQty;
                    dispatchedQty = dem.DispatchedQty;
                    requiredQty = dem.DemandQty;
                    uomId = dem.UomId ?? product.UnitOfMeasureId;

                    pendingPrByProduct.TryGetValue(product.ProductId, out var pend);
                    pendingPrQty = pend.PendingQty;
                    pendingPrId = pend.PrId;
                    pendingPrNumber = pend.PrNumber;

                    // Simplified formula: Shortage = MAX(0, Confirmed SO Quantity - Dispatched Quantity - Total On-Hand)
                    shortage = Math.Max(0m, (confirmedSoQty - dispatchedQty) - totalOnHand);
                    hasShortage = shortage > 0m;
                    isTriggered = hasShortage;

                    additionalPrRequired = Math.Max(0m, shortage - pendingPrQty);

                    calcDetails = $"Confirmed SO: {confirmedSoQty}, Dispatched: {dispatchedQty}, Total On-Hand: {totalOnHand}, Calculated Shortage: {shortage}, Existing Pending PR: {pendingPrQty}, Additional PR Required: {additionalPrRequired}.";

                    // For ConfirmedSalesOrder: do not deduct expired, do not deduct allocated/quarantine, do not add PO supply
                    expiredQuantity = 0m;
                    eligibleOnHand = totalOnHand;
                    totalAllocated = 0m;
                    totalQuarantine = 0m;
                    uncommittedStock = totalOnHand;
                    quantityOnOrder = 0m;
                    netAvailable = totalOnHand;
                    stockPosition = totalOnHand;
                    break;
                }

                case ReplenishmentAssessmentMethod.ReorderLevel:
                {
                    warehouseSettingsDict.TryGetValue(product.ProductId, out var whSetting);
                    var planning = product.GetEffectivePlanningSettings(whSetting);
                    reorderLevel = planning.ReorderLevel;
                    reorderQty = planning.ReorderQuantity;
                    minStockLevel = planning.MinStockQuantity;
                    maxStockLevel = planning.MaxStockQuantity;

                    isTriggered = stockPosition <= planning.ReorderLevel;
                    if (isTriggered)
                    {
                        if (planning.MaxStockQuantity.HasValue && planning.MaxStockQuantity.Value > 0m)
                        {
                            shortage = Math.Max(planning.MaxStockQuantity.Value - stockPosition, planning.ReorderQuantity);
                        }
                        else if (planning.ReorderQuantity > 0m)
                        {
                            shortage = planning.ReorderQuantity;
                        }
                        else
                        {
                            shortage = Math.Max(0m, planning.ReorderLevel - stockPosition);
                        }
                        shortage = Math.Max(0m, shortage);
                        hasShortage = shortage > 0m;
                        calcDetails = $"StockPosition ({stockPosition}) <= ReorderLevel ({planning.ReorderLevel}). Trigger met. Replenishment Quantity: {shortage} (ReorderQty={planning.ReorderQuantity}, MaxStock={planning.MaxStockQuantity?.ToString() ?? "N/A"}).";
                    }
                    else
                    {
                        shortage = 0m;
                        hasShortage = false;
                        calcDetails = $"StockPosition ({stockPosition}) > ReorderLevel ({planning.ReorderLevel}). Trigger not reached.";
                    }
                    requiredQty = shortage;
                    break;
                }

                case ReplenishmentAssessmentMethod.MinimumStock:
                {
                    warehouseSettingsDict.TryGetValue(product.ProductId, out var whSetting);
                    var planning = product.GetEffectivePlanningSettings(whSetting);
                    reorderLevel = planning.ReorderLevel;
                    reorderQty = planning.ReorderQuantity;
                    minStockLevel = planning.MinStockQuantity;
                    maxStockLevel = planning.MaxStockQuantity;

                    decimal minStock = planning.MinStockQuantity ?? 0m;
                    requiredQty = minStock;
                    isTriggered = minStock > 0m && stockPosition < minStock;
                    shortage = isTriggered ? Math.Max(0m, minStock - stockPosition) : 0m;
                    hasShortage = shortage > 0m;
                    calcDetails = isTriggered
                        ? $"StockPosition ({stockPosition}) < MinStock ({minStock}). Deficit to restore minimum level: {shortage}."
                        : $"StockPosition ({stockPosition}) >= MinStock ({minStock}). Minimum stock satisfied.";
                    break;
                }

                case ReplenishmentAssessmentMethod.MaximumStock:
                {
                    warehouseSettingsDict.TryGetValue(product.ProductId, out var whSetting);
                    var planning = product.GetEffectivePlanningSettings(whSetting);
                    reorderLevel = planning.ReorderLevel;
                    reorderQty = planning.ReorderQuantity;
                    minStockLevel = planning.MinStockQuantity;
                    maxStockLevel = planning.MaxStockQuantity;

                    decimal minStock = planning.MinStockQuantity ?? 0m;
                    decimal maxStock = planning.MaxStockQuantity ?? 0m;
                    requiredQty = maxStock;

                    if (minStock > 0m && maxStock > 0m && minStock > maxStock)
                    {
                        warningMessage = $"Inconsistent planning configuration: MinStockQuantity ({minStock}) is greater than MaxStockQuantity ({maxStock}).";
                    }

                    isTriggered = maxStock > 0m && stockPosition < maxStock;
                    shortage = isTriggered ? Math.Max(0m, maxStock - stockPosition) : 0m;
                    hasShortage = shortage > 0m;
                    calcDetails = isTriggered
                        ? $"StockPosition ({stockPosition}) < MaxStock ({maxStock}). Quantity required to reach maximum level: {shortage}."
                        : $"StockPosition ({stockPosition}) >= MaxStock ({maxStock}). Maximum stock satisfied.";
                    break;
                }

                default: // Manual
                {
                    var reqItem = request.Items?.FirstOrDefault(i => i.ProductId == product.ProductId);
                    requiredQty = Math.Max(0m, reqItem?.RequiredQuantity ?? 0m);
                    uomId = reqItem?.UnitOfMeasureId ?? product.UnitOfMeasureId;
                    shortage = Math.Max(0m, requiredQty - netAvailable);
                    hasShortage = shortage > 0m;
                    isTriggered = hasShortage;
                    calcDetails = $"Manual requirement: {requiredQty}, Net Available Stock: {netAvailable}, Shortage: {shortage}.";
                    break;
                }
            }

            if (method != ReplenishmentAssessmentMethod.ConfirmedSalesOrder)
            {
                additionalPrRequired = shortage;
            }

            result.Lines.Add(new ReplenishmentLineAssessmentDto
            {
                ProductId = product.ProductId,
                ProductCode = product.ProductCode,
                ProductName = product.ProductName,
                RequiredQuantity = requiredQty,
                QuantityOnHand = totalOnHand,
                ExpiredQuantity = expiredQuantity,
                EligibleOnHandQuantity = eligibleOnHand,
                QuantityAllocated = totalAllocated,
                QuantityQuarantine = totalQuarantine,
                UncommittedStockQuantity = uncommittedStock,
                QuantityOnOrder = quantityOnOrder,
                NetAvailableStock = netAvailable,
                StockPosition = stockPosition,
                ShortageQuantity = shortage,
                HasShortage = hasShortage,
                ReorderLevel = reorderLevel,
                ReorderQuantity = reorderQty,
                MinStockLevel = minStockLevel,
                MaxStockLevel = maxStockLevel,
                IsTriggered = isTriggered,
                CalculationDetails = calcDetails,
                WarningMessage = warningMessage,
                UnitOfMeasureId = uomId,
                UnitOfMeasure = product.UnitOfMeasure,
                EstimatedUnitPrice = estPrice,
                ConfirmedSoQuantity = confirmedSoQty,
                DispatchedQuantity = dispatchedQty,
                PendingPrQuantity = pendingPrQty,
                AdditionalPrRequiredQuantity = additionalPrRequired,
                PendingPrId = pendingPrId,
                PendingPrNumber = pendingPrNumber
            });
        }

        result.TotalLinesWithShortage = result.Lines.Count(l => l.HasShortage);
        result.HasAnyShortage = result.TotalLinesWithShortage > 0;

        await RecordAssessmentAuditAsync(tenantId, companyId, branchId, warehouse, request, result, actorUserId, actorUserName, null);

        return result;
    }
    catch (Exception ex)
    {
        await RecordAssessmentAuditAsync(tenantId, companyId, branchId, warehouse, request, null, actorUserId, actorUserName, ex.Message);
        throw;
    }
}

    public async Task<DraftPurchaseRequisitionResult> CreateDraftPurchaseRequisitionAsync(
        Guid tenantId,
        Guid companyId,
        Guid branchId,
        CreateReplenishmentPrRequest request,
        Guid actorUserId,
        string actorUserName)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (tenantId == Guid.Empty) throw new ArgumentException("TenantId is required.", nameof(tenantId));
        if (companyId == Guid.Empty) throw new ArgumentException("CompanyId is required.", nameof(companyId));
        if (branchId == Guid.Empty) throw new ArgumentException("BranchId is required.", nameof(branchId));

        if (request.Items == null || request.Items.Count == 0)
        {
            throw new InvalidOperationException("At least one line item is required to create a replenishment Purchase Requisition.");
        }

        try
        {
            // 1. Validate source-document scope (Tenant, Company, and existence)
        if (request.SourceType == ReplenishmentSourceType.SalesOrder || request.SourceType == ReplenishmentSourceType.SalesShipment)
        {
            if (request.SourceEntityId.HasValue && request.SourceEntityId.Value != Guid.Empty)
            {
                var sourceOrder = await _context.SalesOrders
                    .AsNoTracking()
                    .FirstOrDefaultAsync(s => s.TenantId == tenantId && s.Id == request.SourceEntityId.Value && s.IsActive);

                if (sourceOrder == null)
                {
                    throw new KeyNotFoundException($"Source Sales Order '{request.SourceEntityId.Value}' was not found or is inactive.");
                }

                if (sourceOrder.CompanyId != companyId)
                {
                    throw new InvalidOperationException(
                        $"Source Sales Order '{sourceOrder.OrderNumber}' belongs to company '{sourceOrder.CompanyId}', not authorized company '{companyId}'.");
                }
            }
        }

        // 2. Formulate audit & idempotency tags
        string? idemKey = !string.IsNullOrWhiteSpace(request.IdempotencyKey) ? request.IdempotencyKey.Trim() : null;
        string? idemTag = idemKey != null ? $"[IdempotencyKey:{idemKey}]" : null;

        string? sourceTag = (request.SourceEntityId.HasValue && request.SourceEntityId.Value != Guid.Empty)
            ? $"[Source:{request.SourceType}:{request.SourceEntityId.Value}]"
            : null;

        // Resolve effective warehouse before replay matching so the replay identity
        // is consistent for both optional and explicitly selected warehouses.
        Guid effectiveWarehouseId;
        string effectiveWarehouseCode;
        if (request.WarehouseId.HasValue && request.WarehouseId.Value != Guid.Empty)
        {
            var wh = await _context.Warehouses
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.TenantId == tenantId && w.WarehouseId == request.WarehouseId.Value && w.IsActive);

            if (wh == null
                || (wh.CompanyId.HasValue && wh.CompanyId.Value != companyId))
            {
                throw new KeyNotFoundException($"Warehouse '{request.WarehouseId.Value}' not found in authorized company scope.");
            }
            effectiveWarehouseId = wh.WarehouseId;
            effectiveWarehouseCode = wh.WarehouseCode;
        }
        else
        {
            var branchWh = await _context.Warehouses
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.TenantId == tenantId && w.CompanyId == companyId && w.BranchId == branchId && w.IsActive);

            var companyWh = branchWh ?? await _context.Warehouses
                .AsNoTracking()
                .FirstOrDefaultAsync(w => w.TenantId == tenantId && w.CompanyId == companyId && w.IsActive);

            if (companyWh == null)
            {
                throw new InvalidOperationException("No warehouse found for authorized company/branch scope.");
            }
            effectiveWarehouseId = companyWh.WarehouseId;
            effectiveWarehouseCode = companyWh.WarehouseCode;
        }

        string scopedIdempotencyIdentity = idemKey == null
            ? string.Empty
            : BuildScopedReplenishmentIdentity(
                tenantId,
                companyId,
                branchId,
                effectiveWarehouseId,
                request.SourceType,
                request.SourceEntityId,
                idemKey);
        string scopedIdempotencyHash = scopedIdempotencyIdentity.Length == 0
            ? string.Empty
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scopedIdempotencyIdentity)))[..24];

        // 3. Identify existing active Draft PR for the same idempotency key
        // Note: For idemKey replays, return the exact existing PR.
        // For sourceTag without idemKey, we evaluate stock assessment first to see if AdditionalPrRequiredQuantity is needed.
        if (idemTag != null)
        {
            string replayHash = scopedIdempotencyHash;
            var existingPr = await _context.PurchaseRequisitions
                .Include(pr => pr.Items)
                .AsNoTracking()
                .Where(pr => pr.TenantId == tenantId
                          && pr.CompanyId == companyId
                          && pr.BranchId == branchId
                          && pr.IsActive
                          && pr.Status != PurchaseRequisitionStatus.Cancelled
                          && (pr.RequisitionNumber.StartsWith($"PR-REPL-{replayHash}")
                              || (!string.IsNullOrWhiteSpace(request.RequisitionNumber)
                                  && pr.RequisitionNumber == request.RequisitionNumber.Trim()
                                  && pr.Notes != null
                                  && pr.Notes.Contains($"warehouse '{effectiveWarehouseCode}'")
                                  && (sourceTag == null || pr.Notes.Contains(sourceTag)))
                              || (pr.Notes != null
                                  && pr.Notes.Contains(idemTag)
                                  && pr.Notes.Contains($"warehouse '{effectiveWarehouseCode}'")
                                  && (sourceTag == null || pr.Notes.Contains(sourceTag)))))
                .OrderByDescending(pr => pr.RequisitionDate)
                .FirstOrDefaultAsync();

            if (existingPr != null)
            {
                var replayResult = await MapExistingToResultAsync(
                    existingPr,
                    isReused: true,
                    message: $"Existing active Purchase Requisition '{existingPr.RequisitionNumber}' retrieved (idempotency key replay). Zero stock deducted or allocated.");
                await RecordPrCreationAuditAsync(tenantId, companyId, branchId, request, replayResult, actorUserId, actorUserName, null);
                return replayResult;
            }
        }

        // 5. Run stock assessment using ConfirmedSalesOrder method when source is SalesOrder or SalesShipment
        var assessmentReq = new ReplenishmentAssessmentRequest
        {
            WarehouseId = effectiveWarehouseId,
            Method = (request.SourceType == ReplenishmentSourceType.SalesOrder || request.SourceType == ReplenishmentSourceType.SalesShipment)
                ? ReplenishmentAssessmentMethod.ConfirmedSalesOrder
                : ReplenishmentAssessmentMethod.Manual,
            SalesOrderId = (request.SourceType == ReplenishmentSourceType.SalesOrder || request.SourceType == ReplenishmentSourceType.SalesShipment)
                ? request.SourceEntityId
                : null,
            Items = request.Items.Select(i => new ReplenishmentItemDemandDto
            {
                ProductId = i.ProductId,
                RequiredQuantity = i.RequestedQuantity ?? 0m,
                UnitOfMeasureId = i.UnitOfMeasureId,
                Remarks = i.Remarks
            }).ToList()
        };

        var assessment = await AssessStockAsync(tenantId, companyId, branchId, assessmentReq);

        // 6. Build PR lines from additional PR required quantities or explicit requested quantities
        var prItems = new List<CreatePurchaseRequisitionItemRequest>();
        var lineResults = new List<DraftPrLineResultDto>();

        foreach (var reqItem in request.Items)
        {
            var assessedLine = assessment.Lines.FirstOrDefault(l => l.ProductId == reqItem.ProductId);
            if (assessedLine == null) continue;

            decimal orderQty;
            if (reqItem.RequestedQuantity.HasValue && reqItem.RequestedQuantity.Value > 0)
            {
                orderQty = reqItem.RequestedQuantity.Value;
            }
            else
            {
                // When assessed using ConfirmedSalesOrder, use AdditionalPrRequiredQuantity
                orderQty = assessmentReq.Method == ReplenishmentAssessmentMethod.ConfirmedSalesOrder
                    ? assessedLine.AdditionalPrRequiredQuantity
                    : assessedLine.ShortageQuantity;
            }

            if (orderQty <= 0)
            {
                continue;
            }

            decimal? estPrice = reqItem.EstimatedUnitPrice ?? assessedLine.EstimatedUnitPrice;

            prItems.Add(new CreatePurchaseRequisitionItemRequest
            {
                ProductId = reqItem.ProductId,
                UnitOfMeasureId = reqItem.UnitOfMeasureId ?? assessedLine.UnitOfMeasureId,
                Quantity = orderQty,
                EstimatedUnitPrice = estPrice,
                Remarks = !string.IsNullOrWhiteSpace(reqItem.Remarks)
                    ? reqItem.Remarks
                    : $"Replenishment for {assessedLine.ProductCode} (Warehouse: {assessment.WarehouseCode})"
            });

            decimal price = estPrice ?? 0m;
            decimal lineTotal = Math.Round(orderQty * price, 2, MidpointRounding.AwayFromZero);

            lineResults.Add(new DraftPrLineResultDto
            {
                ProductId = assessedLine.ProductId,
                ProductCode = assessedLine.ProductCode,
                RequestedQuantity = assessedLine.RequiredQuantity,
                ShortageQuantity = assessedLine.ShortageQuantity,
                RequisitionQuantity = orderQty,
                EstimatedUnitPrice = price,
                EstimatedLineTotal = lineTotal
            });
        }

        if (prItems.Count == 0)
        {
            // If an active PR exists for this source requirement, return it so the caller can view the pending PR
            if (sourceTag != null)
            {
                var existingPr = await _context.PurchaseRequisitions
                    .Include(pr => pr.Items)
                    .AsNoTracking()
                    .Where(pr => pr.TenantId == tenantId
                              && pr.CompanyId == companyId
                              && pr.BranchId == branchId
                              && pr.IsActive
                              && pr.Status != PurchaseRequisitionStatus.Cancelled
                              && pr.Notes != null
                              && pr.Notes.Contains(sourceTag)
                              && pr.Notes.Contains($"warehouse '{effectiveWarehouseCode}'"))
                    .OrderByDescending(pr => pr.RequisitionDate)
                    .FirstOrDefaultAsync();

                if (existingPr != null)
                {
                    var existingResult = await MapExistingToResultAsync(
                        existingPr,
                        isReused: true,
                        message: $"Existing active Purchase Requisition '{existingPr.RequisitionNumber}' already covers the replenishment requirement. Zero stock deducted or allocated.");
                    await RecordPrCreationAuditAsync(tenantId, companyId, branchId, request, existingResult, actorUserId, actorUserName, null);
                    return existingResult;
                }
            }

            var noPrResult = new DraftPurchaseRequisitionResult
            {
                Status = "None",
                Message = $"No replenishment purchase requisition created. All items have sufficient available stock or pending requisitions at warehouse '{assessment.WarehouseName}'."
            };
            await RecordPrCreationAuditAsync(tenantId, companyId, branchId, request, noPrResult, actorUserId, actorUserName, null);
            return noPrResult;
        }

        // 7. Determine deterministic Requisition Number for atomic DB-level concurrency deduplication
        string reqNumber;
        if (!string.IsNullOrWhiteSpace(request.RequisitionNumber))
        {
            reqNumber = request.RequisitionNumber.Trim();
        }
        else if (idemKey != null && idemTag != null)
        {
            string hash = scopedIdempotencyHash;
            int cancelledCount = await _context.PurchaseRequisitions
                .CountAsync(pr => pr.TenantId == tenantId
                               && pr.CompanyId == companyId
                               && pr.BranchId == branchId
                               && pr.RequisitionNumber.StartsWith($"PR-REPL-{hash}")
                               && pr.Status == PurchaseRequisitionStatus.Cancelled);
            reqNumber = cancelledCount == 0 ? $"PR-REPL-{hash}".ToUpperInvariant() : $"PR-REPL-{hash}-A{cancelledCount + 1}".ToUpperInvariant();
        }
        else if (sourceTag != null)
        {
            string sourceScopeIdentity = BuildScopedReplenishmentIdentity(
                tenantId,
                companyId,
                branchId,
                effectiveWarehouseId,
                request.SourceType,
                request.SourceEntityId,
                null);
            string shortId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceScopeIdentity)))[..12];
            int existingCount = await _context.PurchaseRequisitions
                .CountAsync(pr => pr.TenantId == tenantId
                               && pr.CompanyId == companyId
                               && pr.BranchId == branchId
                               && pr.Notes != null
                               && pr.Notes.Contains(sourceTag)
                               && pr.Notes.Contains($"warehouse '{effectiveWarehouseCode}'"));
            reqNumber = existingCount == 0 ? $"PR-REPL-{shortId}".ToUpperInvariant() : $"PR-REPL-{shortId}-P{existingCount + 1}".ToUpperInvariant();
        }
        else
        {
            reqNumber = $"PR-REPL-{Guid.NewGuid():N}"[..14].ToUpperInvariant();
        }

        // 8. Re-check right before insert in case a concurrent request committed an active PR with the same idemTag
        if (idemTag != null)
        {
            var activeWinner = await _context.PurchaseRequisitions
                .Include(pr => pr.Items)
                .AsNoTracking()
                .FirstOrDefaultAsync(pr => pr.TenantId == tenantId
                                        && pr.CompanyId == companyId
                                        && pr.BranchId == branchId
                                        && pr.IsActive
                                        && pr.Status != PurchaseRequisitionStatus.Cancelled
                                        && ((pr.RequisitionNumber == reqNumber
                                             && pr.Notes != null
                                             && pr.Notes.Contains($"warehouse '{effectiveWarehouseCode}'")
                                             && (sourceTag == null || pr.Notes.Contains(sourceTag)))
                                            || (pr.Notes != null
                                                && pr.Notes.Contains(idemTag)
                                                && pr.Notes.Contains($"warehouse '{effectiveWarehouseCode}'")
                                                && (sourceTag == null || pr.Notes.Contains(sourceTag)))));

            if (activeWinner != null)
            {
                var raceResult = await MapExistingToResultAsync(
                    activeWinner,
                    isReused: true,
                    message: $"Existing active Purchase Requisition '{activeWinner.RequisitionNumber}' retrieved (concurrent race reconciled). Zero stock deducted or allocated.");
                await RecordPrCreationAuditAsync(tenantId, companyId, branchId, request, raceResult, actorUserId, actorUserName, null);
                return raceResult;
            }
        }

        // 9. Assemble business-facing Notes. Idempotency and source GUIDs remain
        // implementation metadata and must not be persisted in PR Notes.
        string sourceRef = request.SourceType != ReplenishmentSourceType.Manual
            ? $"[{request.SourceType}" + (!string.IsNullOrWhiteSpace(request.SourceDocumentNumber) ? $" {request.SourceDocumentNumber}" : "") + "]"
            : "[Replenishment]";

        string notes = $"{sourceRef} Stock replenishment for warehouse '{assessment.WarehouseCode}'." +
                       (!string.IsNullOrWhiteSpace(request.Notes) ? $" {request.Notes.Trim()}" : "");

        var prCreateRequest = new CreatePurchaseRequisitionRequest
        {
            RequisitionNumber = reqNumber,
            RequisitionDate = DateTime.UtcNow,
            RequiredDate = request.RequiredDate ?? DateTime.UtcNow.AddDays(7),
            Notes = notes,
            Items = prItems
        };

        // 9. Delegate to IPurchaseRequisitionService with atomic unique-index collision recovery
        PurchaseRequisition createdPr;
        try
        {
            createdPr = await _purchaseRequisitionService.CreateRequisitionAsync(
                tenantId,
                companyId,
                branchId,
                prCreateRequest,
                actorUserId,
                actorUserName);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            // Database-level atomic concurrency protection: Another concurrent request committed with the same requisition number.
            var collisionWinner = await _context.PurchaseRequisitions
                .Include(pr => pr.Items)
                .AsNoTracking()
                .FirstOrDefaultAsync(pr => pr.TenantId == tenantId
                                        && pr.CompanyId == companyId
                                        && pr.BranchId == branchId
                                        && pr.RequisitionNumber == reqNumber
                                        && pr.Notes != null
                                        && pr.Notes.Contains($"warehouse '{effectiveWarehouseCode}'")
                                        && (sourceTag == null || pr.Notes.Contains(sourceTag)));

            if (collisionWinner != null)
            {
                var collisionResult = await MapExistingToResultAsync(
                    collisionWinner,
                    isReused: true,
                    message: $"Existing active Purchase Requisition '{collisionWinner.RequisitionNumber}' retrieved (concurrent race reconciled). Zero stock deducted or allocated.");
                await RecordPrCreationAuditAsync(tenantId, companyId, branchId, request, collisionResult, actorUserId, actorUserName, null);
                return collisionResult;
            }

            throw;
        }

        var successResult = new DraftPurchaseRequisitionResult
        {
            RequisitionId = createdPr.Id,
            RequisitionNumber = createdPr.RequisitionNumber,
            Status = createdPr.Status.ToString(),
            RequisitionDate = createdPr.RequisitionDate,
            RequiredDate = createdPr.RequiredDate,
            ItemCount = createdPr.Items.Count,
            TotalAmount = createdPr.TotalAmount,
            Items = lineResults,
            IsReused = false,
            Message = $"Draft Purchase Requisition '{createdPr.RequisitionNumber}' created successfully for {createdPr.Items.Count} item(s). Zero stock deducted or allocated."
        };

        await RecordPrCreationAuditAsync(tenantId, companyId, branchId, request, successResult, actorUserId, actorUserName, null);
        return successResult;
    }
    catch (Exception ex)
    {
        await RecordPrCreationAuditAsync(tenantId, companyId, branchId, request, null, actorUserId, actorUserName, ex.Message);
        throw;
    }
}

    public async Task<List<ReplenishmentRequirementDto>> GetPendingRequirementsAsync(
        Guid tenantId,
        Guid companyId,
        Guid branchId)
    {
        var requirements = new List<ReplenishmentRequirementDto>();

        // 1. Confirmed Sales Orders with unfulfilled demand in this company and branch
        var confirmedOrders = await _context.SalesOrders
            .Include(so => so.Items)
            .AsNoTracking()
            .Where(so => so.TenantId == tenantId && so.CompanyId == companyId && so.BranchId == branchId && so.IsActive && so.Status == SalesOrderStatus.Confirmed)
            .OrderByDescending(so => so.OrderDate)
            .Take(100)
            .ToListAsync();

        var warehouses = await _context.Warehouses
            .AsNoTracking()
            .Where(w => w.TenantId == tenantId && w.CompanyId == companyId && (w.BranchId == branchId || !w.BranchId.HasValue) && w.IsActive)
            .ToListAsync();

        var defaultWarehouse = warehouses.FirstOrDefault(w => w.BranchId == branchId) ?? warehouses.FirstOrDefault();

        var confirmedOrderIds = confirmedOrders.Select(o => o.Id).ToList();
        var dispatchedMap = await _context.SalesShipments
            .AsNoTracking()
            .Where(s => s.TenantId == tenantId
                     && confirmedOrderIds.Contains(s.SalesOrderId)
                     && s.IsActive
                     && s.Status != SalesShipmentStatus.Cancelled)
            .SelectMany(s => s.Items.Where(i => i.IsActive), (s, item) => new { item.SalesOrderItemId, item.QuantityDispatched })
            .ToListAsync();

        var dispatchedTotals = dispatchedMap
            .GroupBy(x => x.SalesOrderItemId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.QuantityDispatched));

        foreach (var order in confirmedOrders)
        {
            var unfulfilledLines = order.Items
                .Where(i => i.IsActive && i.Quantity > dispatchedTotals.GetValueOrDefault(i.Id, 0m))
                .ToList();

            if (unfulfilledLines.Count == 0) continue;

            var totalDemand = unfulfilledLines.Sum(i => i.Quantity - dispatchedTotals.GetValueOrDefault(i.Id, 0m));

            requirements.Add(new ReplenishmentRequirementDto
            {
                RequirementId = order.Id,
                RequirementReference = order.OrderNumber,
                WarehouseId = defaultWarehouse?.WarehouseId ?? Guid.Empty,
                WarehouseCode = defaultWarehouse?.WarehouseCode ?? "DEFAULT",
                WarehouseName = defaultWarehouse?.WarehouseName ?? "Branch Default Facility",
                AssessmentMethod = ReplenishmentAssessmentMethod.ConfirmedSalesOrder,
                AssessmentMethodName = "Confirmed Sales Order",
                SourceType = ReplenishmentSourceType.SalesOrder,
                SourceEntityId = order.Id,
                SourceReference = order.OrderNumber,
                ProductSummary = $"{unfulfilledLines.Count} product line(s) awaiting dispatch ({totalDemand:N2} units demand)",
                ProductCount = unfulfilledLines.Count,
                TotalDemandQuantity = totalDemand,
                TargetDate = order.OrderDate,
                CreatedAt = order.CreatedAt,
                Status = "Awaiting Assessment",
                CanRunAssessment = true
            });
        }

        // 2. Planning Trigger Scans for each active warehouse
        foreach (var wh in warehouses)
        {
            // Method 2: Reorder Level
            requirements.Add(new ReplenishmentRequirementDto
            {
                RequirementId = Guid.NewGuid(),
                RequirementReference = $"{wh.WarehouseCode}-REORDER-SCAN",
                WarehouseId = wh.WarehouseId,
                WarehouseCode = wh.WarehouseCode,
                WarehouseName = wh.WarehouseName,
                AssessmentMethod = ReplenishmentAssessmentMethod.ReorderLevel,
                AssessmentMethodName = "Reorder Level",
                SourceType = ReplenishmentSourceType.InventoryPlanning,
                ProductSummary = "Facility inventory reorder point evaluation",
                ProductCount = 0,
                TotalDemandQuantity = 0,
                TargetDate = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow,
                Status = "Ready to Assess",
                CanRunAssessment = true
            });

            // Method 3: Minimum Stock Level
            requirements.Add(new ReplenishmentRequirementDto
            {
                RequirementId = Guid.NewGuid(),
                RequirementReference = $"{wh.WarehouseCode}-MINSTOCK-SCAN",
                WarehouseId = wh.WarehouseId,
                WarehouseCode = wh.WarehouseCode,
                WarehouseName = wh.WarehouseName,
                AssessmentMethod = ReplenishmentAssessmentMethod.MinimumStock,
                AssessmentMethodName = "Minimum Stock Level",
                SourceType = ReplenishmentSourceType.InventoryPlanning,
                ProductSummary = "Safety stock restoration deficit evaluation",
                ProductCount = 0,
                TotalDemandQuantity = 0,
                TargetDate = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow,
                Status = "Ready to Assess",
                CanRunAssessment = true
            });

            // Method 4: Maximum Stock Level
            requirements.Add(new ReplenishmentRequirementDto
            {
                RequirementId = Guid.NewGuid(),
                RequirementReference = $"{wh.WarehouseCode}-MAXSTOCK-SCAN",
                WarehouseId = wh.WarehouseId,
                WarehouseCode = wh.WarehouseCode,
                WarehouseName = wh.WarehouseName,
                AssessmentMethod = ReplenishmentAssessmentMethod.MaximumStock,
                AssessmentMethodName = "Maximum Stock Level",
                SourceType = ReplenishmentSourceType.InventoryPlanning,
                ProductSummary = "Target capacity stock level evaluation",
                ProductCount = 0,
                TotalDemandQuantity = 0,
                TargetDate = DateTime.UtcNow,
                CreatedAt = DateTime.UtcNow,
                Status = "Ready to Assess",
                CanRunAssessment = true
            });
        }

        return requirements;
    }

    public async Task<List<ReplenishmentExecutionHistoryDto>> GetExecutionHistoryAsync(
        Guid tenantId,
        Guid companyId,
        Guid branchId)
    {
        var records = await _context.DomainAuditRecords
            .AsNoTracking()
            .Where(r => r.TenantId == tenantId && r.EntityName == "InventoryReplenishmentRun")
            .OrderByDescending(r => r.Timestamp)
            .Take(100)
            .ToListAsync();

        var list = new List<ReplenishmentExecutionHistoryDto>();
        foreach (var r in records)
        {
            if (string.IsNullOrWhiteSpace(r.NewValues)) continue;
            try
            {
                var detail = JsonSerializer.Deserialize<ReplenishmentExecutionHistoryDetailDto>(r.NewValues);
                if (detail != null)
                {
                    list.Add(detail);
                }
            }
            catch
            {
                // Safely ignore unparseable records
            }
        }

        return list;
    }

    public async Task<ReplenishmentExecutionHistoryDetailDto?> GetExecutionDetailAsync(
        Guid tenantId,
        Guid companyId,
        Guid branchId,
        Guid runId)
    {
        string entityId = runId.ToString();
        var record = await _context.DomainAuditRecords
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.TenantId == tenantId
                                   && r.EntityName == "InventoryReplenishmentRun"
                                   && r.EntityId == entityId);

        if (record == null || string.IsNullOrWhiteSpace(record.NewValues)) return null;

        try
        {
            return JsonSerializer.Deserialize<ReplenishmentExecutionHistoryDetailDto>(record.NewValues);
        }
        catch
        {
            return null;
        }
    }

    private async Task RecordAssessmentAuditAsync(
        Guid tenantId,
        Guid companyId,
        Guid branchId,
        Warehouse? warehouse,
        ReplenishmentAssessmentRequest request,
        ReplenishmentAssessmentResult? result,
        Guid? actorUserId,
        string? actorUserName,
        string? failureReason)
    {
        try
        {
            var runId = Guid.NewGuid();
            var runRef = $"REP-{DateTime.UtcNow:yyyyMMdd}-{runId:N}"[..18].ToUpperInvariant();
            var isSuccess = failureReason == null && result != null;

            var detail = new ReplenishmentExecutionHistoryDetailDto
            {
                RunId = runId,
                RunReference = runRef,
                ExecutedAt = DateTime.UtcNow,
                ExecutedByUserId = actorUserId,
                ExecutedByUserName = !string.IsNullOrWhiteSpace(actorUserName) ? actorUserName : "System",
                WarehouseId = warehouse?.WarehouseId ?? request.WarehouseId,
                WarehouseCode = warehouse?.WarehouseCode ?? string.Empty,
                WarehouseName = warehouse?.WarehouseName ?? "Target Facility",
                AssessmentMethod = request.Method ?? ReplenishmentAssessmentMethod.Manual,
                AssessmentMethodName = GetMethodName(request.Method),
                AssessmentOutcome = isSuccess ? (result!.HasAnyShortage ? "Shortage Detected" : "Stock Adequate") : "Failed",
                TotalProductsAssessed = result?.TotalLinesAssessed ?? 0,
                ShortageLinesCount = result?.LinesWithShortage ?? 0,
                HasAnyShortage = result?.HasAnyShortage ?? false,
                DraftPrOutcome = isSuccess ? (result!.HasAnyShortage ? "Pending PR" : "No PR Needed") : "Failed",
                Comments = isSuccess
                    ? (result!.HasAnyShortage ? $"Assessment identified {result.LinesWithShortage} shortage line(s)." : "Assessment complete. All stock positions adequate.")
                    : $"Assessment failed: {failureReason}",
                FailureReason = failureReason,
                Lines = result?.Lines ?? new List<ReplenishmentLineAssessmentDto>()
            };

            var auditRecord = new DomainAuditRecord
            {
                AuditId = Guid.NewGuid(),
                TenantId = tenantId,
                EntityName = "InventoryReplenishmentRun",
                EntityId = runId.ToString(),
                Action = "AssessStock",
                UserId = actorUserId,
                Timestamp = DateTime.UtcNow,
                NewValues = JsonSerializer.Serialize(detail)
            };

            await _context.DomainAuditRecords.AddAsync(auditRecord);
            await _context.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to persist replenishment assessment audit record.");
        }
    }

    private async Task RecordPrCreationAuditAsync(
        Guid tenantId,
        Guid companyId,
        Guid branchId,
        CreateReplenishmentPrRequest request,
        DraftPurchaseRequisitionResult? result,
        Guid actorUserId,
        string actorUserName,
        string? failureReason)
    {
        try
        {
            var runId = Guid.NewGuid();
            var runRef = $"REP-{DateTime.UtcNow:yyyyMMdd}-{runId:N}"[..18].ToUpperInvariant();
            var isSuccess = failureReason == null && result != null;
            var isPrCreated = isSuccess && result!.Status != "None" && !string.IsNullOrWhiteSpace(result.RequisitionNumber);

            var detail = new ReplenishmentExecutionHistoryDetailDto
            {
                RunId = runId,
                RunReference = runRef,
                ExecutedAt = DateTime.UtcNow,
                ExecutedByUserId = actorUserId,
                ExecutedByUserName = !string.IsNullOrWhiteSpace(actorUserName) ? actorUserName : "System",
                WarehouseId = request.WarehouseId ?? Guid.Empty,
                WarehouseCode = string.Empty,
                WarehouseName = string.Empty,
                AssessmentMethod = ReplenishmentAssessmentMethod.Manual,
                AssessmentMethodName = "Draft PR Generation",
                AssessmentOutcome = isSuccess ? "Completed" : "Failed",
                TotalProductsAssessed = request.Items?.Count ?? 0,
                ShortageLinesCount = request.Items?.Count ?? 0,
                HasAnyShortage = true,
                DraftPrOutcome = isSuccess ? (isPrCreated ? "PR Created" : "No PR Needed") : "Failed",
                PurchaseRequisitionId = isPrCreated ? result!.RequisitionId : null,
                PurchaseRequisitionNumber = isPrCreated ? result!.RequisitionNumber : null,
                TotalRequisitionAmount = isPrCreated ? result!.TotalAmount : 0m,
                Comments = isSuccess ? result!.Message : $"Draft PR generation failed: {failureReason}",
                FailureReason = failureReason,
                CreatedPrLines = result?.Items ?? new List<DraftPrLineResultDto>()
            };

            var auditRecord = new DomainAuditRecord
            {
                AuditId = Guid.NewGuid(),
                TenantId = tenantId,
                EntityName = "InventoryReplenishmentRun",
                EntityId = runId.ToString(),
                Action = "CreateDraftPurchaseRequisition",
                UserId = actorUserId,
                Timestamp = DateTime.UtcNow,
                NewValues = JsonSerializer.Serialize(detail)
            };

            await _context.DomainAuditRecords.AddAsync(auditRecord);
            await _context.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to persist draft PR creation audit record.");
        }
    }

    private static string GetMethodName(ReplenishmentAssessmentMethod? method) => method switch
    {
        ReplenishmentAssessmentMethod.ConfirmedSalesOrder => "Confirmed Sales Order",
        ReplenishmentAssessmentMethod.ReorderLevel => "Reorder Level",
        ReplenishmentAssessmentMethod.MinimumStock => "Minimum Stock Level",
        ReplenishmentAssessmentMethod.MaximumStock => "Maximum Stock Level",
        _ => "Manual / On-Demand"
    };

    private static string BuildScopedReplenishmentIdentity(
        Guid tenantId,
        Guid companyId,
        Guid branchId,
        Guid warehouseId,
        ReplenishmentSourceType sourceType,
        Guid? sourceEntityId,
        string? idempotencyKey)
    {
        return string.Join("|",
            "inventory-replenishment",
            tenantId.ToString("D"),
            companyId.ToString("D"),
            branchId.ToString("D"),
            warehouseId.ToString("D"),
            sourceType.ToString(),
            sourceEntityId?.ToString("D") ?? "none",
            idempotencyKey ?? "none");
    }

    private async Task<DraftPurchaseRequisitionResult> MapExistingToResultAsync(
        PurchaseRequisition pr,
        bool isReused,
        string message)
    {
        var productIds = pr.Items.Select(i => i.ProductId).Distinct().ToList();
        var productMap = await _context.Products
            .AsNoTracking()
            .Where(p => p.TenantId == pr.TenantId && productIds.Contains(p.ProductId))
            .ToDictionaryAsync(p => p.ProductId, p => p.ProductCode);

        var lineResults = pr.Items.Select(item => new DraftPrLineResultDto
        {
            ProductId = item.ProductId,
            ProductCode = productMap.TryGetValue(item.ProductId, out var code) ? code : item.ProductId.ToString(),
            RequestedQuantity = item.Quantity,
            ShortageQuantity = item.Quantity,
            RequisitionQuantity = item.Quantity,
            EstimatedUnitPrice = item.EstimatedUnitPrice,
            EstimatedLineTotal = item.EstimatedLineTotal
        }).ToList();

        return new DraftPurchaseRequisitionResult
        {
            RequisitionId = pr.Id,
            RequisitionNumber = pr.RequisitionNumber,
            Status = pr.Status.ToString(),
            RequisitionDate = pr.RequisitionDate,
            RequiredDate = pr.RequiredDate,
            ItemCount = pr.Items.Count,
            TotalAmount = pr.TotalAmount,
            Items = lineResults,
            IsReused = isReused,
            Message = message
        };
    }
}
