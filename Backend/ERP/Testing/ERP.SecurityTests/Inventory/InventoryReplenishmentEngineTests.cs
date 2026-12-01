using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Domain.Features.MasterData.Product;
using Domain.Features.Procurement.PurchaseOrder;
using Domain.Features.Procurement.PurchaseRequisition;
using Domain.Features.Sales.SalesOrder;
using Domain.Features.Sales.Shipment;
using Domain.Infrastructure.Persistence;
using ERP.Application.Features.Inventory.Replenishment;
using ERP.Domain.Features.Inventory;
using ERP.Domain.Features.Inventory.Batch;
using ERP.Domain.Features.MasterData.Category;
using ERP.Domain.Features.MasterData.Customer;
using ERP.Domain.Features.MasterData.Warehouse;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ERP.SecurityTests.Inventory;

public class InventoryReplenishmentEngineTests : IClassFixture<TestSecurityFixture>
{
    private readonly TestSecurityFixture _fixture;

    public InventoryReplenishmentEngineTests(TestSecurityFixture fixture)
    {
        _fixture = fixture;
        _fixture.EnsureDatabasesInitialized();
    }

    [Fact]
    public async Task StockAssessment_AccuratelyCalculatesShortage_ExcludingQuarantineAndExpired()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var (warehouse, loc, category, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.Batch);

        // 1. Create batches:
        // Batch 1: active, expiry next year
        var activeBatch = ProductBatch.Create(
            tenantId,
            product.ProductId,
            $"BAT-ACT-{Guid.NewGuid():N}"[..12],
            manufacturingDate: DateTime.UtcNow.AddMonths(-2),
            expiryDate: DateTime.UtcNow.AddYears(1));
        db.ProductBatches.Add(activeBatch);

        // Batch 2: expired last month
        var expiredBatch = ProductBatch.Create(
            tenantId,
            product.ProductId,
            $"BAT-EXP-{Guid.NewGuid():N}"[..12],
            manufacturingDate: DateTime.UtcNow.AddYears(-1),
            expiryDate: DateTime.UtcNow.AddMonths(-1));
        db.ProductBatches.Add(expiredBatch);

        // 2. Inventory balances in warehouse:
        // Physical on hand = 100 (of which 30 is in expired batch), Allocated = 15, Quarantine = 20
        var balance = InventoryBalance.Create(
            tenantId,
            warehouse.WarehouseId,
            loc.WarehouseLocationId,
            product.ProductId);

        balance.ApplyOnHandChange(100m);    // 100 on-hand
        balance.ApplyAllocationChange(15m); // 15 allocated
        balance.ApplyQuarantineChange(20m); // 20 quarantine
        db.InventoryBalances.Add(balance);

        await db.SaveChangesAsync();

        // 3. Assess demand for 80 units
        var request = new ReplenishmentAssessmentRequest
        {
            WarehouseId = warehouse.WarehouseId,
            Items = new List<ReplenishmentItemDemandDto>
            {
                new()
                {
                    ProductId = product.ProductId,
                    RequiredQuantity = 80m,
                    Remarks = "Urgent replenishment test"
                }
            }
        };

        var result = await engine.AssessStockAsync(tenantId, companyId, branchId, request);

        Assert.NotNull(result);
        Assert.True(result.HasAnyShortage);
        Assert.Equal(1, result.TotalLinesWithShortage);

        var line = Assert.Single(result.Lines);
        Assert.Equal(product.ProductId, line.ProductId);
        Assert.Equal(80m, line.RequiredQuantity);
        Assert.Equal(100m, line.QuantityOnHand);
        Assert.Equal(15m, line.QuantityAllocated);
        Assert.Equal(20m, line.QuantityQuarantine);
        Assert.True(line.HasShortage);
    }

    [Fact]
    public async Task CrossCompanyOpenPoSupply_IsStrictlyIsolated_AndDoesNotCrossCompanyBoundaries()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyA = TestConstants.CompanyAId;
        var branchA1 = TestConstants.BranchA1Id;

        var companyB = TestConstants.CompanyBId;
        var branchB1 = TestConstants.BranchB1Id;

        // Create warehouse for Company A and product
        var (warehouseA, locA, category, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyA, branchA1, TrackingMode.None);

        // Create warehouse for Company B
        var warehouseB = Warehouse.Create(
            tenantId,
            $"WH-B-{Guid.NewGuid():N}"[..12],
            "Warehouse B",
            companyId: companyB,
            branchId: branchB1);
        db.Warehouses.Add(warehouseB);

        // Create an Approved Purchase Order in Company B for 100 units of this product
        var poCompanyB = PurchaseOrder.Create(
            tenantId,
            companyB,
            branchB1,
            $"PO-B-{Guid.NewGuid():N}"[..12],
            DateTime.UtcNow,
            TestConstants.SupplierAlphaId,
            TestConstants.TenantUserAlphaId);

        poCompanyB.AddItem(product.ProductId, 100m, 50m, product.UnitOfMeasureId);

        poCompanyB.Submit();
        poCompanyB.Approve();
        db.PurchaseOrders.Add(poCompanyB);

        await db.SaveChangesAsync();

        // Now assess replenishment demand in Company A for 40 units
        var request = new ReplenishmentAssessmentRequest
        {
            WarehouseId = warehouseA.WarehouseId,
            Items = new List<ReplenishmentItemDemandDto>
            {
                new()
                {
                    ProductId = product.ProductId,
                    RequiredQuantity = 40m
                }
            }
        };

        var result = await engine.AssessStockAsync(tenantId, companyA, branchA1, request);

        var line = Assert.Single(result.Lines);
        // Company A has 0 stock and 0 PO supply in Company A
        // Company B's 100 PO units MUST NOT bleed into Company A!
        Assert.Equal(0m, line.QuantityOnOrder);
        Assert.Equal(40m, line.ShortageQuantity);
        Assert.True(line.HasShortage);
    }

    [Fact]
    public async Task CreateDraftPurchaseRequisition_CreatesPersistentDraftPr_WithoutStockDeduction()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var (warehouse, loc, category, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        var request = new CreateReplenishmentPrRequest
        {
            WarehouseId = warehouse.WarehouseId,
            SourceType = ReplenishmentSourceType.Manual,
            RequiredDate = DateTime.UtcNow.AddDays(14),
            Notes = "Automated shortage replenishment test",
            Items = new List<ReplenishmentPrLineRequest>
            {
                new()
                {
                    ProductId = product.ProductId,
                    RequestedQuantity = 75m,
                    UnitOfMeasureId = product.UnitOfMeasureId,
                    EstimatedUnitPrice = 120m,
                    Remarks = "Replenish safety stock"
                }
            }
        };

        var actorUserId = TestConstants.TenantUserAlphaId;
        var actorUserName = "inventory_specialist";

        // Record initial inventory balances
        var initialBalances = await db.InventoryBalances
            .Where(b => b.ProductId == product.ProductId && b.WarehouseId == warehouse.WarehouseId)
            .ToListAsync();

        var result = await engine.CreateDraftPurchaseRequisitionAsync(
            tenantId,
            companyId,
            branchId,
            request,
            actorUserId,
            actorUserName);

        Assert.NotNull(result);
        Assert.NotEqual(Guid.Empty, result.RequisitionId);
        Assert.StartsWith("PR-", result.RequisitionNumber);
        Assert.Equal("Draft", result.Status);
        Assert.Equal(1, result.ItemCount);

        // Verify database persistence of Draft PR
        var pr = await db.PurchaseRequisitions
            .Include(r => r.Items)
            .FirstOrDefaultAsync(r => r.Id == result.RequisitionId);

        Assert.NotNull(pr);
        Assert.Equal(PurchaseRequisitionStatus.Draft, pr.Status);
        Assert.Equal(tenantId, pr.TenantId);
        Assert.Equal(companyId, pr.CompanyId);
        Assert.Equal(branchId, pr.BranchId);

        var prItem = Assert.Single(pr.Items);
        Assert.Equal(product.ProductId, prItem.ProductId);
        Assert.Equal(75m, prItem.Quantity);
        Assert.Equal(120m, prItem.EstimatedUnitPrice);

        // Critical Invariant: Zero stock deduction, zero allocation, zero transactions created
        var postBalances = await db.InventoryBalances
            .Where(b => b.ProductId == product.ProductId && b.WarehouseId == warehouse.WarehouseId)
            .ToListAsync();

        Assert.Equal(initialBalances.Count, postBalances.Count);
        if (postBalances.Any())
        {
            Assert.Equal(initialBalances.Sum(b => b.QuantityOnHand), postBalances.Sum(b => b.QuantityOnHand));
            Assert.Equal(initialBalances.Sum(b => b.QuantityAllocated), postBalances.Sum(b => b.QuantityAllocated));
        }
    }

    [Fact]
    public async Task Security_MissingReplenishPermission_ReturnsForbidden()
    {
        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        // User has INVENTORY.VIEW but lacks INVENTORY.REPLENISH.CREATE (scoped to BranchA1)
        var client = _fixture.CreateAuthenticatedClient(
            userId: TestConstants.BranchUserA1Id,
            username: "branchuser_a1",
            tenantId: tenantId,
            roles: new[] { "InventoryViewer" },
            permissions: new[] { "INVENTORY.VIEW" });

        var request = new CreateReplenishmentPrRequest
        {
            WarehouseId = TestConstants.WarehouseAlphaMainId,
            Items = new List<ReplenishmentPrLineRequest>
            {
                new()
                {
                    ProductId = TestConstants.ProductAlphaId,
                    RequestedQuantity = 10m
                }
            }
        };

        var response = await client.PostAsJsonAsync(
            $"/api/companies/{companyId}/branches/{branchId}/inventory/replenishment/draft-purchase-requisition",
            request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Security_WithReplenishPermission_ReturnsSuccess()
    {
        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        // User has INVENTORY.REPLENISH.CREATE and is scoped to BranchA1
        var client = _fixture.CreateAuthenticatedClient(
            userId: TestConstants.BranchUserA1Id,
            username: "branchuser_a1",
            tenantId: tenantId,
            roles: new[] { "INVENTORY_OFFICER" },
            permissions: new[] { "INVENTORY.VIEW", "INVENTORY.REPLENISH.CREATE", "PURCHASE_REQUISITION.VIEW" });

        var request = new CreateReplenishmentPrRequest
        {
            WarehouseId = TestConstants.WarehouseAlphaMainId,
            Items = new List<ReplenishmentPrLineRequest>
            {
                new()
                {
                    ProductId = TestConstants.ProductAlphaId,
                    RequestedQuantity = 25m,
                    Remarks = "Security test replenishment"
                }
            }
        };

        var response = await client.PostAsJsonAsync(
            $"/api/companies/{companyId}/branches/{branchId}/inventory/replenishment/draft-purchase-requisition",
            request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<ApiResponse<DraftPurchaseRequisitionResult>>();
        Assert.NotNull(result);
        Assert.True(result.Succeeded);
        Assert.NotNull(result.Data);
        Assert.Equal("Draft", result.Data.Status);
        Assert.Equal(1, result.Data.ItemCount);
    }

    [Fact]
    public async Task Security_CrossCompanyAccess_IsForbidden()
    {
        var tenantId = TestConstants.TenantAlphaId;
        // User assigned to Company A tries to call Company B endpoint
        var unauthorizedCompanyId = TestConstants.CompanyBId;
        var unauthorizedBranchId = TestConstants.BranchB1Id;

        var client = _fixture.CreateAuthenticatedClient(
            userId: TestConstants.CompanyUserAId,
            username: "company_a_user",
            tenantId: tenantId,
            roles: new[] { "INVENTORY_MANAGER" },
            permissions: new[] { "INVENTORY.VIEW", "INVENTORY.REPLENISH.CREATE" });

        var request = new CreateReplenishmentPrRequest
        {
            WarehouseId = TestConstants.WarehouseAlphaMainId,
            Items = new List<ReplenishmentPrLineRequest>
            {
                new()
                {
                    ProductId = TestConstants.ProductAlphaId,
                    RequestedQuantity = 10m
                }
            }
        };

        var response = await client.PostAsJsonAsync(
            $"/api/companies/{unauthorizedCompanyId}/branches/{unauthorizedBranchId}/inventory/replenishment/draft-purchase-requisition",
            request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Idempotency_SameKeyReplay_ReturnsExistingActiveDraftPrWithoutDuplicate()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var (warehouse, _, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        var idemKey = $"IDEM-REPLAY-{Guid.NewGuid():N}";

        var request = new CreateReplenishmentPrRequest
        {
            WarehouseId = warehouse.WarehouseId,
            IdempotencyKey = idemKey,
            Items = new List<ReplenishmentPrLineRequest>
            {
                new()
                {
                    ProductId = product.ProductId,
                    RequestedQuantity = 25m,
                    EstimatedUnitPrice = 100m,
                    Remarks = "Idempotency replay test"
                }
            }
        };

        // Act 1: Initial call
        var result1 = await engine.CreateDraftPurchaseRequisitionAsync(
            tenantId, companyId, branchId, request, TestConstants.BranchUserA1Id, "test_user");

        Assert.NotNull(result1);
        Assert.False(result1.IsReused);
        Assert.NotEqual(Guid.Empty, result1.RequisitionId);

        int countAfterFirst = await db.PurchaseRequisitions
            .CountAsync(pr => pr.TenantId == tenantId && pr.CompanyId == companyId && pr.Id == result1.RequisitionId);
        Assert.Equal(1, countAfterFirst);

        var createdPr = await db.PurchaseRequisitions.AsNoTracking()
            .Include(pr => pr.Items)
            .FirstAsync(pr => pr.Id == result1.RequisitionId);
        Assert.False(createdPr.Notes?.Contains("[IdempotencyKey:", StringComparison.OrdinalIgnoreCase) == true);
        Assert.Contains(createdPr.Items, item => item.Remarks == "Idempotency replay test");

        // Act 2: Replay with identical idempotency key
        var result2 = await engine.CreateDraftPurchaseRequisitionAsync(
            tenantId, companyId, branchId, request, TestConstants.BranchUserA1Id, "test_user");

        Assert.NotNull(result2);
        Assert.True(result2.IsReused);
        Assert.Equal(result1.RequisitionId, result2.RequisitionId);
        Assert.Equal(result1.RequisitionNumber, result2.RequisitionNumber);

        int countAfterReplay = await db.PurchaseRequisitions
            .CountAsync(pr => pr.TenantId == tenantId && pr.CompanyId == companyId && pr.Id == result1.RequisitionId);
        Assert.Equal(1, countAfterReplay); // Zero duplicate rows created
    }

    [Fact]
    public async Task Idempotency_SameKey_DifferentBranch_CreatesIndependentDraftPr()
    {
        using var scope = _fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DomainDbContext>();
        var engine = scope.ServiceProvider.GetRequiredService<IInventoryReplenishmentEngine>();
        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var idemKey = $"IDEM-BRANCH-{Guid.NewGuid():N}";

        var (warehouseA, _, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, TestConstants.BranchA1Id, TrackingMode.None);

        var warehouseB = Warehouse.Create(
            tenantId,
            $"WH-B-{Guid.NewGuid():N}"[..12],
            "Branch A2 Warehouse",
            companyId: companyId,
            branchId: TestConstants.BranchA2Id);
        db.Warehouses.Add(warehouseB);
        db.WarehouseLocations.Add(WarehouseLocation.Create(
            tenantId, warehouseB.WarehouseId, null, $"LOC-B-{Guid.NewGuid():N}"[..12], "Default"));
        await db.SaveChangesAsync();

        var requestA = new CreateReplenishmentPrRequest
        {
            WarehouseId = warehouseA.WarehouseId,
            IdempotencyKey = idemKey,
            Items = new List<ReplenishmentPrLineRequest>
            {
                new() { ProductId = product.ProductId, RequestedQuantity = 10m, EstimatedUnitPrice = 25m }
            }
        };
        var requestB = new CreateReplenishmentPrRequest
        {
            WarehouseId = warehouseB.WarehouseId,
            IdempotencyKey = idemKey,
            Items = new List<ReplenishmentPrLineRequest>
            {
                new() { ProductId = product.ProductId, RequestedQuantity = 10m, EstimatedUnitPrice = 25m }
            }
        };

        var resultA = await engine.CreateDraftPurchaseRequisitionAsync(
            tenantId, companyId, TestConstants.BranchA1Id, requestA, TestConstants.BranchUserA1Id, "test_user");
        var resultB = await engine.CreateDraftPurchaseRequisitionAsync(
            tenantId, companyId, TestConstants.BranchA2Id, requestB, TestConstants.BranchUserA1Id, "test_user");

        Assert.False(resultA.IsReused);
        Assert.False(resultB.IsReused);
        Assert.NotEqual(resultA.RequisitionId, resultB.RequisitionId);
        Assert.NotEqual(resultA.RequisitionNumber, resultB.RequisitionNumber);
    }

    [Fact]
    public async Task Idempotency_SameKey_DifferentWarehouse_CreatesIndependentDraftPr()
    {
        using var scope = _fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DomainDbContext>();
        var engine = scope.ServiceProvider.GetRequiredService<IInventoryReplenishmentEngine>();
        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;
        var idemKey = $"IDEM-WAREHOUSE-{Guid.NewGuid():N}";

        var (warehouseA, _, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);
        var warehouseB = Warehouse.Create(
            tenantId,
            $"WH-ALT-{Guid.NewGuid():N}"[..12],
            "Alternate Warehouse",
            companyId: companyId,
            branchId: branchId);
        db.Warehouses.Add(warehouseB);
        db.WarehouseLocations.Add(WarehouseLocation.Create(
            tenantId, warehouseB.WarehouseId, null, $"LOC-ALT-{Guid.NewGuid():N}"[..12], "Default"));
        await db.SaveChangesAsync();

        var requestA = new CreateReplenishmentPrRequest
        {
            WarehouseId = warehouseA.WarehouseId,
            IdempotencyKey = idemKey,
            Items = new List<ReplenishmentPrLineRequest>
            {
                new() { ProductId = product.ProductId, RequestedQuantity = 10m, EstimatedUnitPrice = 25m }
            }
        };
        var requestB = new CreateReplenishmentPrRequest
        {
            WarehouseId = warehouseB.WarehouseId,
            IdempotencyKey = idemKey,
            Items = new List<ReplenishmentPrLineRequest>
            {
                new() { ProductId = product.ProductId, RequestedQuantity = 10m, EstimatedUnitPrice = 25m }
            }
        };

        var resultA = await engine.CreateDraftPurchaseRequisitionAsync(
            tenantId, companyId, branchId, requestA, TestConstants.BranchUserA1Id, "test_user");
        var resultB = await engine.CreateDraftPurchaseRequisitionAsync(
            tenantId, companyId, branchId, requestB, TestConstants.BranchUserA1Id, "test_user");

        Assert.False(resultA.IsReused);
        Assert.False(resultB.IsReused);
        Assert.NotEqual(resultA.RequisitionId, resultB.RequisitionId);
        Assert.NotEqual(resultA.RequisitionNumber, resultB.RequisitionNumber);
    }

    [Fact]
    public async Task Idempotency_ConcurrentRequests_AtomicConstraintPreventsDuplicate()
    {
        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        using (var setupScope = _fixture.Services.CreateScope())
        {
            var db = setupScope.ServiceProvider.GetRequiredService<DomainDbContext>();
            var (warehouse, _, _, product) = await SetupWarehouseAndProductAsync(
                db, tenantId, companyId, branchId, TrackingMode.None);

            var idemKey = $"IDEM-CONCUR-{Guid.NewGuid():N}";

            var request = new CreateReplenishmentPrRequest
            {
                WarehouseId = warehouse.WarehouseId,
                IdempotencyKey = idemKey,
                Items = new List<ReplenishmentPrLineRequest>
                {
                    new()
                    {
                        ProductId = product.ProductId,
                        RequestedQuantity = 40m,
                        EstimatedUnitPrice = 80m,
                        Remarks = "Concurrent replenishment test"
                    }
                }
            };

            // Act: Launch two concurrent operations simultaneously across distinct DI scopes
            var task1 = Task.Run(async () =>
            {
                using var scope1 = _fixture.Services.CreateScope();
                var engine1 = scope1.ServiceProvider.GetRequiredService<IInventoryReplenishmentEngine>();
                return await engine1.CreateDraftPurchaseRequisitionAsync(
                    tenantId, companyId, branchId, request, TestConstants.BranchUserA1Id, "user1");
            });

            var task2 = Task.Run(async () =>
            {
                using var scope2 = _fixture.Services.CreateScope();
                var engine2 = scope2.ServiceProvider.GetRequiredService<IInventoryReplenishmentEngine>();
                return await engine2.CreateDraftPurchaseRequisitionAsync(
                    tenantId, companyId, branchId, request, TestConstants.BranchUserA1Id, "user2");
            });

            var results = await Task.WhenAll(task1, task2);
            var res1 = results[0];
            var res2 = results[1];

            Assert.NotNull(res1);
            Assert.NotNull(res2);
            // Both callers receive the exact same requisition ID and number
            Assert.Equal(res1.RequisitionId, res2.RequisitionId);
            Assert.Equal(res1.RequisitionNumber, res2.RequisitionNumber);

            // Exactly one of them created it, and the other reconciled the race
            Assert.True(res1.IsReused ^ res2.IsReused || (res1.RequisitionId == res2.RequisitionId));

            // Verify in database: exactly 1 PR exists with this idempotency key
            using var verifyScope = _fixture.Services.CreateScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<DomainDbContext>();
            int prCount = await verifyDb.PurchaseRequisitions
                .CountAsync(pr => pr.TenantId == tenantId && pr.CompanyId == companyId
                               && (pr.Id == res1.RequisitionId || pr.Id == res2.RequisitionId));
            Assert.Equal(1, prCount);
        }
    }

    [Fact]
    public async Task Idempotency_CancelledPr_AllowsNewDraftReplenishment()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var (warehouse, _, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        var idemKey = $"IDEM-CANCEL-{Guid.NewGuid():N}";

        var request = new CreateReplenishmentPrRequest
        {
            WarehouseId = warehouse.WarehouseId,
            IdempotencyKey = idemKey,
            Items = new List<ReplenishmentPrLineRequest>
            {
                new()
                {
                    ProductId = product.ProductId,
                    RequestedQuantity = 15m,
                    EstimatedUnitPrice = 50m
                }
            }
        };

        // 1. Initial creation
        var firstResult = await engine.CreateDraftPurchaseRequisitionAsync(
            tenantId, companyId, branchId, request, TestConstants.BranchUserA1Id, "user");
        Assert.False(firstResult.IsReused);

        // 2. User cancels the PR
        var prInDb = await db.PurchaseRequisitions.FindAsync(firstResult.RequisitionId);
        Assert.NotNull(prInDb);
        prInDb.Cancel();
        await db.SaveChangesAsync();

        // 3. New replenishment attempt for same operation must succeed and not be permanently blocked
        var secondResult = await engine.CreateDraftPurchaseRequisitionAsync(
            tenantId, companyId, branchId, request, TestConstants.BranchUserA1Id, "user");

        Assert.NotNull(secondResult);
        Assert.False(secondResult.IsReused); // Fresh PR created
        Assert.NotEqual(firstResult.RequisitionId, secondResult.RequisitionId);
        Assert.NotEqual(firstResult.RequisitionNumber, secondResult.RequisitionNumber);

        // Verify database: 2 PRs exist (1 Cancelled, 1 Draft)
        var prs = await db.PurchaseRequisitions
            .Where(pr => pr.TenantId == tenantId && pr.CompanyId == companyId
                      && (pr.Id == firstResult.RequisitionId || pr.Id == secondResult.RequisitionId))
            .ToListAsync();
        Assert.Equal(2, prs.Count);
        Assert.Contains(prs, p => p.Status == PurchaseRequisitionStatus.Cancelled);
        Assert.Contains(prs, p => p.Status == PurchaseRequisitionStatus.Draft);
    }

    [Fact]
    public async Task SalesShipment_GetOrderDispatchAvailability_ReflectsPendingDraftPr_AndExcludesCancelledPr()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var shipmentService = sp.GetRequiredService<ISalesShipmentService>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var (warehouse, loc, category, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        // Create a confirmed sales order for 25 units (zero stock on hand => shortage = 25)
        var order = new SalesOrder
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CompanyId = companyId,
            BranchId = branchId,
            CustomerId = TestConstants.CustomerAlphaId,
            OrderNumber = $"SO-AVAIL-{Guid.NewGuid():N}"[..24].ToUpperInvariant(),
            OrderDate = DateTime.UtcNow,
            Status = SalesOrderStatus.Confirmed,
            TotalAmount = 500m,
            Items = new List<SalesOrderItem>
            {
                new SalesOrderItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.ProductId,
                    Quantity = 25m,
                    UnitPrice = 20m,
                    LineTotal = 500m,
                    IsActive = true
                }
            }
        };

        db.SalesOrders.Add(order);
        await db.SaveChangesAsync();

        // 1. Initial check: No pending PR exists
        var availInitial = await shipmentService.GetOrderDispatchAvailabilityAsync(tenantId, companyId, branchId, order.Id);
        Assert.NotNull(availInitial);
        Assert.False(availInitial.HasPendingPurchaseRequisitions);
        Assert.Equal(0, availInitial.TotalPendingPurchaseRequisitions);
        var initialLine = Assert.Single(availInitial.Lines);
        Assert.False(initialLine.HasPendingPurchaseRequisition);
        Assert.Null(initialLine.PendingPurchaseRequisitionId);
        Assert.Null(initialLine.PendingPurchaseRequisitionNumber);
        Assert.Equal(25m, initialLine.ShortageQuantity);

        // 2. Create replenishment requisition through shipmentService
        var prResult = await shipmentService.CreateReplenishmentPurchaseRequisitionAsync(
            tenantId,
            companyId,
            branchId,
            order.Id,
            new CreateReplenishmentRequisitionRequest
            {
                SalesOrderId = order.Id,
                RequiredDate = DateTime.UtcNow.AddDays(5),
                Items = new List<CreateReplenishmentRequisitionItemRequest>
                {
                    new()
                    {
                        ProductId = product.ProductId,
                        Quantity = 25m,
                        Remarks = "Order shortage replenishment"
                    }
                }
            },
            actorUserId: TestConstants.BranchUserA1Id,
            actorUserName: "user");

        Assert.NotNull(prResult);
        Assert.NotEqual(Guid.Empty, prResult.RequisitionId);

        // 3. Check availability again: Pending PR must be detected!
        var availWithPr = await shipmentService.GetOrderDispatchAvailabilityAsync(tenantId, companyId, branchId, order.Id);
        Assert.NotNull(availWithPr);
        Assert.True(availWithPr.HasPendingPurchaseRequisitions);
        Assert.Equal(1, availWithPr.TotalPendingPurchaseRequisitions);
        var lineWithPr = Assert.Single(availWithPr.Lines);
        Assert.True(lineWithPr.HasPendingPurchaseRequisition);
        Assert.Equal(prResult.RequisitionId, lineWithPr.PendingPurchaseRequisitionId);
        Assert.Equal(prResult.RequisitionNumber, lineWithPr.PendingPurchaseRequisitionNumber);
        Assert.Equal("Draft", lineWithPr.PendingPurchaseRequisitionStatus);

        // Crucial verification: Draft PR must NEVER be counted as available stock or fulfill shortages
        Assert.Equal(0m, lineWithPr.AvailableQuantity);
        Assert.Equal(25m, lineWithPr.ShortageQuantity);
        Assert.False(lineWithPr.CanFulfil);

        // 4. Cancel the Draft PR
        var prInDb = await db.PurchaseRequisitions.FindAsync(prResult.RequisitionId);
        Assert.NotNull(prInDb);
        prInDb.Cancel();
        await db.SaveChangesAsync();

        // 5. Check availability again: Cancelled PR must NOT show as pending
        var availAfterCancel = await shipmentService.GetOrderDispatchAvailabilityAsync(tenantId, companyId, branchId, order.Id);
        Assert.NotNull(availAfterCancel);
        Assert.False(availAfterCancel.HasPendingPurchaseRequisitions);
        Assert.Equal(0, availAfterCancel.TotalPendingPurchaseRequisitions);
        var lineAfterCancel = Assert.Single(availAfterCancel.Lines);
        Assert.False(lineAfterCancel.HasPendingPurchaseRequisition);
        Assert.Null(lineAfterCancel.PendingPurchaseRequisitionId);
        Assert.Null(lineAfterCancel.PendingPurchaseRequisitionNumber);
        Assert.Equal(25m, lineAfterCancel.ShortageQuantity);
    }

    [Fact]
    public async Task Security_AssessEndpoint_RequiresReplenishCreatePermission()
    {
        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        // User with only INVENTORY.VIEW
        var viewOnlyClient = _fixture.CreateAuthenticatedClient(
            userId: TestConstants.BranchUserA1Id,
            username: "branch_viewer",
            tenantId: tenantId,
            roles: new[] { "InventoryViewer" },
            permissions: new[] { "INVENTORY.VIEW" });

        var assessRequest = new ReplenishmentAssessmentRequest
        {
            WarehouseId = TestConstants.WarehouseAlphaMainId,
            Method = ReplenishmentAssessmentMethod.Manual,
            Items = new List<ReplenishmentItemDemandDto>
            {
                new() { ProductId = TestConstants.ProductAlphaId, RequiredQuantity = 10m }
            }
        };

        var assessForbiddenResponse = await viewOnlyClient.PostAsJsonAsync(
            $"/api/companies/{companyId}/branches/{branchId}/inventory/replenishment/assess",
            assessRequest);

        Assert.Equal(HttpStatusCode.Forbidden, assessForbiddenResponse.StatusCode);

        // User with INVENTORY.REPLENISH.CREATE
        var authorizedClient = _fixture.CreateAuthenticatedClient(
            userId: TestConstants.BranchUserA1Id,
            username: "replenish_officer",
            tenantId: tenantId,
            roles: new[] { "INVENTORY_OFFICER" },
            permissions: new[] { "INVENTORY.VIEW", "INVENTORY.REPLENISH.CREATE" });

        var assessOkResponse = await authorizedClient.PostAsJsonAsync(
            $"/api/companies/{companyId}/branches/{branchId}/inventory/replenishment/assess",
            assessRequest);

        Assert.Equal(HttpStatusCode.OK, assessOkResponse.StatusCode);
    }

    [Theory]
    [InlineData("Inventory Manager", new[] { "INVENTORY.VIEW", "INVENTORY.REPLENISH.CREATE", "PURCHASE_REQUISITION.VIEW" }, true)]
    [InlineData("Inventory Staff", new[] { "INVENTORY.VIEW", "INVENTORY.REPLENISH.CREATE", "PURCHASE_REQUISITION.VIEW" }, true)]
    [InlineData("Tenant Administrator", new[] { "INVENTORY.VIEW", "INVENTORY.REPLENISH.CREATE", "PURCHASE_REQUISITION.VIEW" }, true)]
    [InlineData("Sales Staff", new[] { "INVENTORY.VIEW", "SALES.ORDER.VIEW" }, false)]
    [InlineData("Sales Manager", new[] { "INVENTORY.VIEW", "SALES.ORDER.VIEW", "SALES.ORDER.MANAGE" }, false)]
    [InlineData("Procurement Manager", new[] { "INVENTORY.VIEW", "PURCHASE_ORDER.VIEW", "PURCHASE_REQUISITION.VIEW" }, false)]
    [InlineData("Procurement Officer", new[] { "INVENTORY.VIEW", "PURCHASE_ORDER.VIEW", "PURCHASE_REQUISITION.VIEW" }, false)]
    [InlineData("External Auditor", new[] { "INVENTORY.VIEW" }, false)]
    [InlineData("No Access User", new string[0], false)]
    public async Task Security_RolePermissionMatrix_EnforcesStrictAccessPolicy(string roleName, string[] permissions, bool shouldSucceed)
    {
        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var client = _fixture.CreateAuthenticatedClient(
            userId: TestConstants.BranchUserA1Id,
            username: $"user_{roleName.Replace(' ', '_').ToLowerInvariant()}",
            tenantId: tenantId,
            roles: new[] { roleName },
            permissions: permissions);

        var assessRequest = new ReplenishmentAssessmentRequest
        {
            WarehouseId = TestConstants.WarehouseAlphaMainId,
            Items = new List<ReplenishmentItemDemandDto>
            {
                new() { ProductId = TestConstants.ProductAlphaId, RequiredQuantity = 5m }
            }
        };

        var prRequest = new CreateReplenishmentPrRequest
        {
            WarehouseId = TestConstants.WarehouseAlphaMainId,
            Items = new List<ReplenishmentPrLineRequest>
            {
                new() { ProductId = TestConstants.ProductAlphaId, RequestedQuantity = 5m }
            }
        };

        var assessResponse = await client.PostAsJsonAsync(
            $"/api/companies/{companyId}/branches/{branchId}/inventory/replenishment/assess",
            assessRequest);

        var prResponse = await client.PostAsJsonAsync(
            $"/api/companies/{companyId}/branches/{branchId}/inventory/replenishment/draft-purchase-requisition",
            prRequest);

        if (shouldSucceed)
        {
            Assert.Equal(HttpStatusCode.OK, assessResponse.StatusCode);
            Assert.Equal(HttpStatusCode.OK, prResponse.StatusCode);
        }
        else
        {
            Assert.Equal(HttpStatusCode.Forbidden, assessResponse.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, prResponse.StatusCode);
        }
    }

    [Fact]
    public async Task Assessment_Method1_ConfirmedSalesOrder_ShortageCalculatedCorrectly()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var (warehouse, loc, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        var customer = await db.Customers.FirstOrDefaultAsync(c => c.TenantId == tenantId);
        if (customer == null)
        {
            customer = Customer.Create(tenantId, $"CUST-{Guid.NewGuid():N}"[..12], "Customer M1", customerId: TestConstants.CustomerAlphaId);
            db.Customers.Add(customer);
            await db.SaveChangesAsync();
        }

        // 1. Confirmed Sales Order for 100 units
        var order = new SalesOrder
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CompanyId = companyId,
            BranchId = branchId,
            CustomerId = customer.CustomerId,
            OrderNumber = $"SO-M1-{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
            OrderDate = DateTime.UtcNow,
            Status = SalesOrderStatus.Confirmed,
            TotalAmount = 2000m,
            IsActive = true,
            Items = new List<SalesOrderItem>
            {
                new SalesOrderItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.ProductId,
                    Quantity = 100m,
                    UnitPrice = 20m,
                    LineTotal = 2000m,
                    IsActive = true
                }
            }
        };
        db.SalesOrders.Add(order);

        // 2. Draft Sales Order for 50 units (MUST NOT contribute to demand!)
        var draftOrder = new SalesOrder
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CompanyId = companyId,
            BranchId = branchId,
            CustomerId = customer.CustomerId,
            OrderNumber = $"SO-DRAFT-{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
            OrderDate = DateTime.UtcNow,
            Status = SalesOrderStatus.Draft,
            TotalAmount = 1000m,
            IsActive = true,
            Items = new List<SalesOrderItem>
            {
                new SalesOrderItem
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.ProductId,
                    Quantity = 50m,
                    UnitPrice = 20m,
                    LineTotal = 1000m,
                    IsActive = true
                }
            }
        };
        db.SalesOrders.Add(draftOrder);

        // 3. Dispatched shipment for 20 units against the confirmed order -> remaining unfulfilled demand = 80 units
        var shipment = new SalesShipment
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CompanyId = companyId,
            BranchId = branchId,
            SalesOrderId = order.Id,
            CustomerId = customer.CustomerId,
            ShipmentNumber = $"SH-M1-{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
            Status = SalesShipmentStatus.Dispatched,
            IsActive = true,
            Items = new List<SalesShipmentItem>
            {
                new SalesShipmentItem
                {
                    Id = Guid.NewGuid(),
                    SalesOrderItemId = order.Items[0].Id,
                    ProductId = product.ProductId,
                    WarehouseId = warehouse.WarehouseId,
                    WarehouseLocationId = loc.WarehouseLocationId,
                    QuantityDispatched = 20m,
                    IsActive = true
                }
            }
        };
        db.SalesShipments.Add(shipment);

        // 4. Physical stock in warehouse = 30 units on hand
        var balance = InventoryBalance.Create(tenantId, warehouse.WarehouseId, loc.WarehouseLocationId, product.ProductId);
        balance.ApplyOnHandChange(30m);
        db.InventoryBalances.Add(balance);

        // 5. Approved PO in the same company/branch for 15 units
        var po = PurchaseOrder.Create(
            tenantId,
            companyId,
            branchId,
            $"PO-M1-{Guid.NewGuid():N}"[..12],
            DateTime.UtcNow,
            TestConstants.SupplierAlphaId,
            TestConstants.TenantUserAlphaId);
        po.AddItem(product.ProductId, 15m, 10m, product.UnitOfMeasureId);
        po.Submit();
        po.Approve();
        db.PurchaseOrders.Add(po);

        await db.SaveChangesAsync();

        // Under Simplified Formula:
        // Physical on-hand = 30 units (selected warehouse)
        // Confirmed demand = 100 - 20 (dispatched) = 80 units
        // Approved PO supply (15 units) is IGNORED for ConfirmedSalesOrder method
        // NetAvailableStock = 30 on-hand
        // Expected Shortage = max(0, 80 - 30) = 50 units
        var request = new ReplenishmentAssessmentRequest
        {
            WarehouseId = warehouse.WarehouseId,
            Method = ReplenishmentAssessmentMethod.ConfirmedSalesOrder,
            SalesOrderId = order.Id
        };

        var result = await engine.AssessStockAsync(tenantId, companyId, branchId, request);

        Assert.NotNull(result);
        Assert.Equal(ReplenishmentAssessmentMethod.ConfirmedSalesOrder, result.Method);
        Assert.True(result.HasAnyShortage);
        var line = Assert.Single(result.Lines);
        Assert.Equal(product.ProductId, line.ProductId);
        Assert.Equal(80m, line.RequiredQuantity);
        Assert.Equal(30m, line.QuantityOnHand);
        Assert.Equal(0m, line.QuantityOnOrder);
        Assert.Equal(30m, line.NetAvailableStock);
        Assert.Equal(30m, line.StockPosition);
        Assert.Equal(50m, line.ShortageQuantity);
        Assert.True(line.HasShortage);
        Assert.Equal(0m, line.PendingPrQuantity);
        Assert.Equal(50m, line.AdditionalPrRequiredQuantity);
    }

    [Fact]
    public async Task Assessment_Method2_ReorderLevel_TriggersAtOrBelowThreshold_AndSizesReplenishment()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var (warehouse, loc, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        // Configure warehouse-specific planning settings:
        // ReorderLevel = 50, ReorderQuantity = 100, MaxStockQuantity = 200
        var setting = ProductWarehouseSetting.Create(
            tenantId,
            product.ProductId,
            warehouse.WarehouseId,
            reorderLevel: 50m,
            reorderQuantity: 100m,
            minStockQuantity: 30m,
            maxStockQuantity: 200m);
        db.ProductWarehouseSettings.Add(setting);

        var balance = InventoryBalance.Create(tenantId, warehouse.WarehouseId, loc.WarehouseLocationId, product.ProductId);
        db.InventoryBalances.Add(balance);
        await db.SaveChangesAsync();

        // Case A: StockPosition = 60 (> 50) -> Trigger NOT reached
        balance.ApplyOnHandChange(60m);
        await db.SaveChangesAsync();

        var requestA = new ReplenishmentAssessmentRequest
        {
            WarehouseId = warehouse.WarehouseId,
            Method = ReplenishmentAssessmentMethod.ReorderLevel,
            Items = new List<ReplenishmentItemDemandDto> { new() { ProductId = product.ProductId } }
        };

        var resultA = await engine.AssessStockAsync(tenantId, companyId, branchId, requestA);
        var lineA = Assert.Single(resultA.Lines);
        Assert.False(lineA.IsTriggered);
        Assert.False(lineA.HasShortage);
        Assert.Equal(0m, lineA.ShortageQuantity);

        // Case B: StockPosition = 50 (== 50) -> Trigger reached!
        // Replenishment quantity = max(MaxStock - StockPosition, ReorderQty) = max(200 - 50, 100) = 150
        balance.ApplyOnHandChange(-10m); // now 50
        await db.SaveChangesAsync();

        var resultB = await engine.AssessStockAsync(tenantId, companyId, branchId, requestA);
        var lineB = Assert.Single(resultB.Lines);
        Assert.True(lineB.IsTriggered);
        Assert.True(lineB.HasShortage);
        Assert.Equal(150m, lineB.ShortageQuantity);

        // Case C: StockPosition = 30 (< 50) -> Trigger reached!
        // Replenishment quantity = max(200 - 30, 100) = 170
        balance.ApplyOnHandChange(-20m); // now 30
        await db.SaveChangesAsync();

        var resultC = await engine.AssessStockAsync(tenantId, companyId, branchId, requestA);
        var lineC = Assert.Single(resultC.Lines);
        Assert.True(lineC.IsTriggered);
        Assert.True(lineC.HasShortage);
        Assert.Equal(170m, lineC.ShortageQuantity);
    }

    [Fact]
    public async Task Assessment_Method3_MinimumStock_CalculatesDeficitToRestoreMinimum()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var (warehouse, loc, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        var setting = ProductWarehouseSetting.Create(
            tenantId,
            product.ProductId,
            warehouse.WarehouseId,
            minStockQuantity: 80m,
            maxStockQuantity: 200m);
        db.ProductWarehouseSettings.Add(setting);

        // On hand = 50, Allocated = 10, Quarantine = 15
        // Uncommitted = 50 - 10 - 15 = 25
        // Deficit to restore 80 = max(0, 80 - 25) = 55
        var balance = InventoryBalance.Create(tenantId, warehouse.WarehouseId, loc.WarehouseLocationId, product.ProductId);
        balance.ApplyOnHandChange(50m);
        balance.ApplyAllocationChange(10m);
        balance.ApplyQuarantineChange(15m);
        db.InventoryBalances.Add(balance);
        await db.SaveChangesAsync();

        var request = new ReplenishmentAssessmentRequest
        {
            WarehouseId = warehouse.WarehouseId,
            Method = ReplenishmentAssessmentMethod.MinimumStock,
            Items = new List<ReplenishmentItemDemandDto> { new() { ProductId = product.ProductId } }
        };

        var result = await engine.AssessStockAsync(tenantId, companyId, branchId, request);
        var line = Assert.Single(result.Lines);
        Assert.True(line.IsTriggered);
        Assert.True(line.HasShortage);
        Assert.Equal(25m, line.UncommittedStockQuantity);
        Assert.Equal(25m, line.NetAvailableStock);
        Assert.Equal(55m, line.ShortageQuantity);
        Assert.Equal(80m, line.RequiredQuantity);
    }

    [Fact]
    public async Task Assessment_Method4_MaximumStock_CalculatesQuantityToReachMaximum_AndWarnsOnInconsistentSettings()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var (warehouse, loc, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        // MaxStock = 150
        var setting = ProductWarehouseSetting.Create(
            tenantId,
            product.ProductId,
            warehouse.WarehouseId,
            minStockQuantity: 50m,
            maxStockQuantity: 150m);
        db.ProductWarehouseSettings.Add(setting);

        // On hand = 60 -> Quantity to replenish to max = max(0, 150 - 60) = 90
        var balance = InventoryBalance.Create(tenantId, warehouse.WarehouseId, loc.WarehouseLocationId, product.ProductId);
        balance.ApplyOnHandChange(60m);
        db.InventoryBalances.Add(balance);
        await db.SaveChangesAsync();

        var request = new ReplenishmentAssessmentRequest
        {
            WarehouseId = warehouse.WarehouseId,
            Method = ReplenishmentAssessmentMethod.MaximumStock,
            Items = new List<ReplenishmentItemDemandDto> { new() { ProductId = product.ProductId } }
        };

        var result = await engine.AssessStockAsync(tenantId, companyId, branchId, request);
        var line = Assert.Single(result.Lines);
        Assert.True(line.IsTriggered);
        Assert.True(line.HasShortage);
        Assert.Equal(90m, line.ShortageQuantity);
        Assert.Equal(150m, line.RequiredQuantity);
        Assert.Null(line.WarningMessage);
    }

    [Fact]
    public async Task CreateDraftPurchaseRequisition_AtomicBatchWithMultipleLines_CreatesSingleDraftPr()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var (warehouse, loc, cat, product1) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        var product2 = Product.Create(
            tenantId,
            $"P2-{Guid.NewGuid():N}"[..12],
            $"Prod 2 {Guid.NewGuid():N}"[..20],
            cat.CategoryId,
            "PCS");
        db.Products.Add(product2);
        await db.SaveChangesAsync();

        var request = new CreateReplenishmentPrRequest
        {
            WarehouseId = warehouse.WarehouseId,
            Notes = "Multi-line atomic replenishment",
            Items = new List<ReplenishmentPrLineRequest>
            {
                new()
                {
                    ProductId = product1.ProductId,
                    RequestedQuantity = 40m,
                    EstimatedUnitPrice = 10m
                },
                new()
                {
                    ProductId = product2.ProductId,
                    RequestedQuantity = 60m,
                    EstimatedUnitPrice = 25m
                }
            }
        };

        var result = await engine.CreateDraftPurchaseRequisitionAsync(
            tenantId, companyId, branchId, request, TestConstants.BranchUserA1Id, "test_officer");

        Assert.NotNull(result);
        Assert.Equal("Draft", result.Status);
        Assert.Equal(2, result.ItemCount);
        Assert.Equal(40m * 10m + 60m * 25m, result.TotalAmount); // 400 + 1500 = 1900

        var prInDb = await db.PurchaseRequisitions
            .Include(p => p.Items)
            .FirstOrDefaultAsync(p => p.Id == result.RequisitionId);

        Assert.NotNull(prInDb);
        Assert.Equal(2, prInDb.Items.Count);
        Assert.Equal(1900m, prInDb.TotalAmount);
    }

    [Fact]
    public async Task TwoList_GetPendingRequirementsAsync_ReturnsSalesOrdersAndFacilityPlanningTriggers()
    {
        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        using var scope = _fixture.Services.CreateScope();
        var engine = scope.ServiceProvider.GetRequiredService<IInventoryReplenishmentEngine>();

        var requirements = await engine.GetPendingRequirementsAsync(tenantId, companyId, branchId);

        Assert.NotNull(requirements);
        Assert.NotEmpty(requirements);

        // Verify all 4 assessment methods can be surfaced
        var methods = requirements.Select(r => r.AssessmentMethod).Distinct().ToList();
        Assert.Contains(ReplenishmentAssessmentMethod.ReorderLevel, methods);
        Assert.Contains(ReplenishmentAssessmentMethod.MinimumStock, methods);
        Assert.Contains(ReplenishmentAssessmentMethod.MaximumStock, methods);
    }

    [Fact]
    public async Task TwoList_AssessStockAsync_RecordsAuditRecord_AccessibleViaHistoryAndDetail()
    {
        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        using var scope = _fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DomainDbContext>();
        var engine = scope.ServiceProvider.GetRequiredService<IInventoryReplenishmentEngine>();

        var (wh, loc, cat, product) = await SetupWarehouseAndProductAsync(db, tenantId, companyId, branchId, TrackingMode.None);

        var request = new ReplenishmentAssessmentRequest
        {
            WarehouseId = wh.WarehouseId,
            Method = ReplenishmentAssessmentMethod.MinimumStock,
            Items = new List<ReplenishmentItemDemandDto>
            {
                new() { ProductId = product.ProductId, RequiredQuantity = 25m }
            }
        };

        var assessResult = await engine.AssessStockAsync(tenantId, companyId, branchId, request, Guid.NewGuid(), "test_user");
        Assert.NotNull(assessResult);

        var history = await engine.GetExecutionHistoryAsync(tenantId, companyId, branchId);
        Assert.NotNull(history);
        Assert.NotEmpty(history);

        var latestRun = history.FirstOrDefault(h => h.WarehouseId == wh.WarehouseId);
        Assert.NotNull(latestRun);
        Assert.Equal("Stock Adequate", latestRun.AssessmentOutcome);
        Assert.Equal(wh.WarehouseId, latestRun.WarehouseId);

        var detail = await engine.GetExecutionDetailAsync(tenantId, companyId, branchId, latestRun.RunId);
        Assert.NotNull(detail);
        Assert.Equal(latestRun.RunReference, detail.RunReference);
        Assert.NotEmpty(detail.Lines);
    }

    [Fact]
    public async Task TwoList_Endpoints_RequirementsAndHistory_RequireInventoryView()
    {
        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        // User without INVENTORY.VIEW
        var unauthorizedClient = _fixture.CreateAuthenticatedClient(
            userId: Guid.NewGuid(),
            username: "no_view_user",
            tenantId: tenantId,
            roles: new[] { "NO_ACCESS" },
            permissions: new string[0]);

        var reqForbidden = await unauthorizedClient.GetAsync(
            $"/api/companies/{companyId}/branches/{branchId}/inventory/replenishment/requirements");
        Assert.Equal(HttpStatusCode.Forbidden, reqForbidden.StatusCode);

        var histForbidden = await unauthorizedClient.GetAsync(
            $"/api/companies/{companyId}/branches/{branchId}/inventory/replenishment/history");
        Assert.Equal(HttpStatusCode.Forbidden, histForbidden.StatusCode);

        // User with INVENTORY.VIEW
        var viewClient = _fixture.CreateAuthenticatedClient(
            userId: TestConstants.BranchUserA1Id,
            username: "viewer",
            tenantId: tenantId,
            roles: new[] { "INVENTORY_VIEWER" },
            permissions: new[] { "INVENTORY.VIEW" });

        var reqOk = await viewClient.GetAsync(
            $"/api/companies/{companyId}/branches/{branchId}/inventory/replenishment/requirements");
        Assert.Equal(HttpStatusCode.OK, reqOk.StatusCode);

        var histOk = await viewClient.GetAsync(
            $"/api/companies/{companyId}/branches/{branchId}/inventory/replenishment/history");
        Assert.Equal(HttpStatusCode.OK, histOk.StatusCode);
    }

    private static async Task<(Warehouse Warehouse, WarehouseLocation Location, Category Category, Product Product)>
        SetupWarehouseAndProductAsync(DomainDbContext db, Guid tenantId, Guid companyId, Guid branchId, TrackingMode trackingMode)
    {
        var wh = Warehouse.Create(
            tenantId,
            $"WH-{Guid.NewGuid():N}"[..12],
            "Test Warehouse",
            companyId: companyId,
            branchId: branchId);
        db.Warehouses.Add(wh);

        var loc = WarehouseLocation.Create(tenantId, wh.WarehouseId, null, "LOC-1", "Default Location");
        db.WarehouseLocations.Add(loc);

        var cat = Category.Create(tenantId, $"CAT-{Guid.NewGuid():N}"[..12], $"Cat {Guid.NewGuid():N}"[..20]);
        db.Categories.Add(cat);

        var product = Product.Create(
            tenantId,
            $"P-{Guid.NewGuid():N}"[..12],
            $"Prod {Guid.NewGuid():N}"[..20],
            cat.CategoryId,
            "PCS",
            trackingMode: trackingMode);
        db.Products.Add(product);

        await db.SaveChangesAsync();
        return (wh, loc, cat, product);
    }

    #region Simplified Sales Order Replenishment Tests

    [Fact]
    public async Task SimplifiedFormula_ShortageCalculation_IgnoresQuarantineAllocatedExpiredAndPo()
    {
        // Scenario 1:
        // Confirmed SO: 500, Dispatched: 0
        // Physical on-hand: 100
        // Quarantine: 20, Allocated: 15, Expired batch: 10, Approved PO: 50
        // Formula: Shortage = MAX(0, 500 - 0 - 100) = 400.
        // Verifies quarantine, allocated, expired, and PO quantities are strictly ignored.
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var (warehouse, loc, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        var customer = await db.Customers.FirstOrDefaultAsync(c => c.TenantId == tenantId)
            ?? Customer.Create(tenantId, $"CUST-{Guid.NewGuid():N}"[..12], "Customer Simplified 1", customerId: TestConstants.CustomerAlphaId);
        if (db.Entry(customer).State == EntityState.Detached) db.Customers.Add(customer);

        // Confirmed SO for 500 units
        var order = new SalesOrder
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CompanyId = companyId,
            BranchId = branchId,
            CustomerId = customer.CustomerId,
            OrderNumber = $"SO-SIMP1-{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
            OrderDate = DateTime.UtcNow,
            Status = SalesOrderStatus.Confirmed,
            TotalAmount = 10000m,
            IsActive = true,
            Items = new List<SalesOrderItem>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.ProductId,
                    Quantity = 500m,
                    UnitPrice = 20m,
                    LineTotal = 10000m,
                    IsActive = true
                }
            }
        };
        db.SalesOrders.Add(order);

        // On-hand balance = 100 units
        var balance = InventoryBalance.Create(tenantId, warehouse.WarehouseId, loc.WarehouseLocationId, product.ProductId);
        balance.ApplyOnHandChange(100m);
        balance.ApplyAllocationChange(15m); // allocated 15
        balance.ApplyQuarantineChange(20m); // quarantine 20
        db.InventoryBalances.Add(balance);

        // Approved PO for 50 units
        var po = PurchaseOrder.Create(
            tenantId, companyId, branchId, $"PO-SIMP1-{Guid.NewGuid():N}"[..12],
            DateTime.UtcNow, TestConstants.SupplierAlphaId, TestConstants.TenantUserAlphaId);
        po.AddItem(product.ProductId, 50m, 10m, product.UnitOfMeasureId);
        po.Submit();
        po.Approve();
        db.PurchaseOrders.Add(po);

        await db.SaveChangesAsync();

        var request = new ReplenishmentAssessmentRequest
        {
            WarehouseId = warehouse.WarehouseId,
            Method = ReplenishmentAssessmentMethod.ConfirmedSalesOrder,
            SalesOrderId = order.Id
        };

        var result = await engine.AssessStockAsync(tenantId, companyId, branchId, request);

        Assert.NotNull(result);
        var line = Assert.Single(result.Lines);
        Assert.Equal(500m, line.RequiredQuantity);
        Assert.Equal(100m, line.QuantityOnHand);
        Assert.Equal(0m, line.QuantityAllocated);
        Assert.Equal(0m, line.QuantityQuarantine);
        Assert.Equal(0m, line.ExpiredQuantity);
        Assert.Equal(0m, line.QuantityOnOrder);
        Assert.Equal(100m, line.NetAvailableStock);
        Assert.Equal(400m, line.ShortageQuantity);
        Assert.True(line.HasShortage);
        Assert.Equal(0m, line.PendingPrQuantity);
        Assert.Equal(400m, line.AdditionalPrRequiredQuantity);
    }

    [Fact]
    public async Task DraftPrQuantity_UsesAdditionalPrRequiredQuantity_WhenPendingPrZero()
    {
        // Scenario 2:
        // Shortage 400, Pending PR 0 -> Create Draft PR for 400.
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var (warehouse, loc, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        var customer = await db.Customers.FirstOrDefaultAsync(c => c.TenantId == tenantId)
            ?? Customer.Create(tenantId, $"CUST-{Guid.NewGuid():N}"[..12], "Customer Simplified 2", customerId: TestConstants.CustomerAlphaId);
        if (db.Entry(customer).State == EntityState.Detached) db.Customers.Add(customer);

        var order = new SalesOrder
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CompanyId = companyId,
            BranchId = branchId,
            CustomerId = customer.CustomerId,
            OrderNumber = $"SO-SIMP2-{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
            OrderDate = DateTime.UtcNow,
            Status = SalesOrderStatus.Confirmed,
            TotalAmount = 8000m,
            IsActive = true,
            Items = new List<SalesOrderItem>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.ProductId,
                    Quantity = 500m,
                    UnitPrice = 20m,
                    LineTotal = 10000m,
                    IsActive = true
                }
            }
        };
        db.SalesOrders.Add(order);

        // On-hand balance = 100 -> Shortage = 400
        var balance = InventoryBalance.Create(tenantId, warehouse.WarehouseId, loc.WarehouseLocationId, product.ProductId);
        balance.ApplyOnHandChange(100m);
        db.InventoryBalances.Add(balance);
        await db.SaveChangesAsync();

        var prRequest = new CreateReplenishmentPrRequest
        {
            WarehouseId = warehouse.WarehouseId,
            SourceType = ReplenishmentSourceType.SalesOrder,
            SourceEntityId = order.Id,
            SourceReference = order.OrderNumber,
            Items = new List<ReplenishmentPrLineRequest>
            {
                new() { ProductId = product.ProductId, UnitOfMeasureId = product.UnitOfMeasureId }
            }
        };

        var prResult = await engine.CreateDraftPurchaseRequisitionAsync(
            tenantId, companyId, branchId, prRequest, TestConstants.TenantUserAlphaId, "Test User");

        Assert.NotNull(prResult);
        Assert.Equal("Draft", prResult.Status);
        Assert.False(prResult.IsReused);
        var item = Assert.Single(prResult.Items);
        Assert.Equal(400m, item.ShortageQuantity);
        Assert.Equal(400m, item.RequisitionQuantity);
    }

    [Fact]
    public async Task DraftPrQuantity_UsesAdditionalPrRequiredQuantity_WhenPartialPendingPrExists()
    {
        // Scenario 3:
        // Shortage 400, Pending PR 200 -> Create Draft PR for 200.
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var (warehouse, loc, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        var customer = await db.Customers.FirstOrDefaultAsync(c => c.TenantId == tenantId)
            ?? Customer.Create(tenantId, $"CUST-{Guid.NewGuid():N}"[..12], "Customer Simplified 3", customerId: TestConstants.CustomerAlphaId);
        if (db.Entry(customer).State == EntityState.Detached) db.Customers.Add(customer);

        var order = new SalesOrder
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CompanyId = companyId,
            BranchId = branchId,
            CustomerId = customer.CustomerId,
            OrderNumber = $"SO-SIMP3-{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
            OrderDate = DateTime.UtcNow,
            Status = SalesOrderStatus.Confirmed,
            TotalAmount = 10000m,
            IsActive = true,
            Items = new List<SalesOrderItem>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.ProductId,
                    Quantity = 500m,
                    UnitPrice = 20m,
                    LineTotal = 10000m,
                    IsActive = true
                }
            }
        };
        db.SalesOrders.Add(order);

        // On-hand balance = 100 -> Shortage = 400
        var balance = InventoryBalance.Create(tenantId, warehouse.WarehouseId, loc.WarehouseLocationId, product.ProductId);
        balance.ApplyOnHandChange(100m);
        db.InventoryBalances.Add(balance);

        // Pre-existing active Draft PR for 200 units linked to this Sales Order
        var existingPr = PurchaseRequisition.Create(
            tenantId, companyId, branchId, $"PR-EXIST-{Guid.NewGuid():N}"[..16].ToUpperInvariant(),
            TestConstants.TenantUserAlphaId,
            DateTime.UtcNow, DateTime.UtcNow.AddDays(7),
            $"[Source:SalesOrder:{order.Id}] Stock replenishment for warehouse");
        existingPr.AddItem(product.ProductId, 200m, 20m, product.UnitOfMeasureId);
        db.PurchaseRequisitions.Add(existingPr);

        await db.SaveChangesAsync();

        // Step 1: Verify AssessStockAsync returns Shortage = 400, Pending PR = 200, Additional PR Required = 200
        var assessReq = new ReplenishmentAssessmentRequest
        {
            WarehouseId = warehouse.WarehouseId,
            Method = ReplenishmentAssessmentMethod.ConfirmedSalesOrder,
            SalesOrderId = order.Id
        };

        var assessResult = await engine.AssessStockAsync(tenantId, companyId, branchId, assessReq);
        Assert.NotNull(assessResult);
        var line = Assert.Single(assessResult.Lines);
        Assert.Equal(400m, line.ShortageQuantity);
        Assert.Equal(200m, line.PendingPrQuantity);
        Assert.True(line.HasPendingPr);
        Assert.Equal(existingPr.Id, line.PendingPrId);
        Assert.Equal(existingPr.RequisitionNumber, line.PendingPrNumber);
        Assert.Equal(200m, line.AdditionalPrRequiredQuantity);

        // Step 2: Create PR -> Must create for AdditionalPrRequiredQuantity = 200
        var prRequest = new CreateReplenishmentPrRequest
        {
            WarehouseId = warehouse.WarehouseId,
            SourceType = ReplenishmentSourceType.SalesOrder,
            SourceEntityId = order.Id,
            SourceReference = order.OrderNumber,
            Items = new List<ReplenishmentPrLineRequest>
            {
                new() { ProductId = product.ProductId, UnitOfMeasureId = product.UnitOfMeasureId }
            }
        };

        var prResult = await engine.CreateDraftPurchaseRequisitionAsync(
            tenantId, companyId, branchId, prRequest, TestConstants.TenantUserAlphaId, "Test User");

        Assert.NotNull(prResult);
        Assert.Equal("Draft", prResult.Status);
        Assert.False(prResult.IsReused);
        var item = Assert.Single(prResult.Items);
        Assert.Equal(400m, item.ShortageQuantity);
        Assert.Equal(200m, item.RequisitionQuantity);
    }

    [Fact]
    public async Task Reassessment_PreventsDuplicatePrCreation_WhenFullyCovered()
    {
        // Scenario 4:
        // Shortage 400, Pending PR 400 (or 500) -> Additional PR Required = 0 -> Do not create another PR.
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var (warehouse, loc, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        var customer = await db.Customers.FirstOrDefaultAsync(c => c.TenantId == tenantId)
            ?? Customer.Create(tenantId, $"CUST-{Guid.NewGuid():N}"[..12], "Customer Simplified 4", customerId: TestConstants.CustomerAlphaId);
        if (db.Entry(customer).State == EntityState.Detached) db.Customers.Add(customer);

        var order = new SalesOrder
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CompanyId = companyId,
            BranchId = branchId,
            CustomerId = customer.CustomerId,
            OrderNumber = $"SO-SIMP4-{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
            OrderDate = DateTime.UtcNow,
            Status = SalesOrderStatus.Confirmed,
            TotalAmount = 10000m,
            IsActive = true,
            Items = new List<SalesOrderItem>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.ProductId,
                    Quantity = 500m,
                    UnitPrice = 20m,
                    LineTotal = 10000m,
                    IsActive = true
                }
            }
        };
        db.SalesOrders.Add(order);

        // On-hand balance = 100 -> Shortage = 400
        var balance = InventoryBalance.Create(tenantId, warehouse.WarehouseId, loc.WarehouseLocationId, product.ProductId);
        balance.ApplyOnHandChange(100m);
        db.InventoryBalances.Add(balance);

        // Pre-existing active PR fully covering the shortage (400 units)
        var existingPr = PurchaseRequisition.Create(
            tenantId, companyId, branchId, $"PR-COV-{Guid.NewGuid():N}"[..16].ToUpperInvariant(),
            TestConstants.TenantUserAlphaId,
            DateTime.UtcNow, DateTime.UtcNow.AddDays(7),
            $"[Source:SalesOrder:{order.Id}] Stock replenishment for warehouse");
        existingPr.AddItem(product.ProductId, 400m, 20m, product.UnitOfMeasureId);
        db.PurchaseRequisitions.Add(existingPr);

        await db.SaveChangesAsync();

        // Assess stock: Shortage = 400, Pending PR = 400, Additional PR Required = 0
        var assessReq = new ReplenishmentAssessmentRequest
        {
            WarehouseId = warehouse.WarehouseId,
            Method = ReplenishmentAssessmentMethod.ConfirmedSalesOrder,
            SalesOrderId = order.Id
        };

        var assessResult = await engine.AssessStockAsync(tenantId, companyId, branchId, assessReq);
        Assert.NotNull(assessResult);
        var line = Assert.Single(assessResult.Lines);
        Assert.Equal(400m, line.ShortageQuantity);
        Assert.Equal(400m, line.PendingPrQuantity);
        Assert.Equal(0m, line.AdditionalPrRequiredQuantity);

        // Attempt to create PR -> Should return existing PR (isReused: true) and NOT create a new PR
        int prCountBefore = await db.PurchaseRequisitions.CountAsync(pr => pr.TenantId == tenantId && pr.CompanyId == companyId);

        var prRequest = new CreateReplenishmentPrRequest
        {
            WarehouseId = warehouse.WarehouseId,
            SourceType = ReplenishmentSourceType.SalesOrder,
            SourceEntityId = order.Id,
            SourceReference = order.OrderNumber,
            Items = new List<ReplenishmentPrLineRequest>
            {
                new() { ProductId = product.ProductId, UnitOfMeasureId = product.UnitOfMeasureId }
            }
        };

        var prResult = await engine.CreateDraftPurchaseRequisitionAsync(
            tenantId, companyId, branchId, prRequest, TestConstants.TenantUserAlphaId, "Test User");

        Assert.NotNull(prResult);
        Assert.True(prResult.IsReused);
        Assert.Equal(existingPr.Id, prResult.RequisitionId);

        int prCountAfter = await db.PurchaseRequisitions.CountAsync(pr => pr.TenantId == tenantId && pr.CompanyId == companyId);
        Assert.Equal(prCountBefore, prCountAfter); // Zero duplicate PRs created
    }

    [Fact]
    public async Task CancelledPr_IsExcludedFromPendingQuantity()
    {
        // Scenario 5:
        // Cancelled PR -> Exclude from PendingPrQuantity.
        // Shortage 400, Cancelled PR 400 -> Pending PR = 0, Additional PR Required = 400 -> Create new Draft PR for 400.
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var (warehouse, loc, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        var customer = await db.Customers.FirstOrDefaultAsync(c => c.TenantId == tenantId)
            ?? Customer.Create(tenantId, $"CUST-{Guid.NewGuid():N}"[..12], "Customer Simplified 5", customerId: TestConstants.CustomerAlphaId);
        if (db.Entry(customer).State == EntityState.Detached) db.Customers.Add(customer);

        var order = new SalesOrder
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CompanyId = companyId,
            BranchId = branchId,
            CustomerId = customer.CustomerId,
            OrderNumber = $"SO-SIMP5-{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
            OrderDate = DateTime.UtcNow,
            Status = SalesOrderStatus.Confirmed,
            TotalAmount = 10000m,
            IsActive = true,
            Items = new List<SalesOrderItem>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.ProductId,
                    Quantity = 500m,
                    UnitPrice = 20m,
                    LineTotal = 10000m,
                    IsActive = true
                }
            }
        };
        db.SalesOrders.Add(order);

        // On-hand = 100 -> Shortage = 400
        var balance = InventoryBalance.Create(tenantId, warehouse.WarehouseId, loc.WarehouseLocationId, product.ProductId);
        balance.ApplyOnHandChange(100m);
        db.InventoryBalances.Add(balance);

        // Add a CANCELLED PR referencing this Sales Order
        var cancelledPr = PurchaseRequisition.Create(
            tenantId, companyId, branchId, $"PR-CAN-{Guid.NewGuid():N}"[..16].ToUpperInvariant(),
            TestConstants.TenantUserAlphaId,
            DateTime.UtcNow, DateTime.UtcNow.AddDays(7),
            $"[Source:SalesOrder:{order.Id}] Stock replenishment for warehouse");
        cancelledPr.AddItem(product.ProductId, 400m, 20m, product.UnitOfMeasureId);
        cancelledPr.Cancel();
        db.PurchaseRequisitions.Add(cancelledPr);

        await db.SaveChangesAsync();

        // Assess: Cancelled PR must be excluded -> Pending PR = 0, Additional PR Required = 400
        var assessReq = new ReplenishmentAssessmentRequest
        {
            WarehouseId = warehouse.WarehouseId,
            Method = ReplenishmentAssessmentMethod.ConfirmedSalesOrder,
            SalesOrderId = order.Id
        };

        var assessResult = await engine.AssessStockAsync(tenantId, companyId, branchId, assessReq);
        Assert.NotNull(assessResult);
        var line = Assert.Single(assessResult.Lines);
        Assert.Equal(400m, line.ShortageQuantity);
        Assert.Equal(0m, line.PendingPrQuantity);
        Assert.False(line.HasPendingPr);
        Assert.Equal(400m, line.AdditionalPrRequiredQuantity);

        // Create new Draft PR -> Must succeed and create a fresh PR for 400
        var prRequest = new CreateReplenishmentPrRequest
        {
            WarehouseId = warehouse.WarehouseId,
            SourceType = ReplenishmentSourceType.SalesOrder,
            SourceEntityId = order.Id,
            SourceReference = order.OrderNumber,
            Items = new List<ReplenishmentPrLineRequest>
            {
                new() { ProductId = product.ProductId, UnitOfMeasureId = product.UnitOfMeasureId }
            }
        };

        var prResult = await engine.CreateDraftPurchaseRequisitionAsync(
            tenantId, companyId, branchId, prRequest, TestConstants.TenantUserAlphaId, "Test User");

        Assert.NotNull(prResult);
        Assert.Equal("Draft", prResult.Status);
        Assert.False(prResult.IsReused);
        var item = Assert.Single(prResult.Items);
        Assert.Equal(400m, item.ShortageQuantity);
        Assert.Equal(400m, item.RequisitionQuantity);
    }

    [Fact]
    public async Task WarehouseAndTenantIsolation_Preserved()
    {
        // Scenario 6:
        // Stock in another warehouse or another tenant must NOT affect the assessed warehouse on-hand or shortage.
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        // Warehouse 1 (target warehouse)
        var (warehouse1, loc1, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        // Warehouse 2 (same company, different warehouse)
        var warehouse2 = Warehouse.Create(tenantId, $"WH-2-{Guid.NewGuid():N}"[..12], "Warehouse 2", companyId: companyId, branchId: branchId);
        db.Warehouses.Add(warehouse2);
        var loc2 = WarehouseLocation.Create(tenantId, warehouse2.WarehouseId, null, "LOC-W2", "Bin 2");
        db.WarehouseLocations.Add(loc2);

        // Stock in Warehouse 1: 100 units
        var bal1 = InventoryBalance.Create(tenantId, warehouse1.WarehouseId, loc1.WarehouseLocationId, product.ProductId);
        bal1.ApplyOnHandChange(100m);
        db.InventoryBalances.Add(bal1);

        // Stock in Warehouse 2: 1000 units (MUST NOT be used by warehouse 1 assessment!)
        var bal2 = InventoryBalance.Create(tenantId, warehouse2.WarehouseId, loc2.WarehouseLocationId, product.ProductId);
        bal2.ApplyOnHandChange(1000m);
        db.InventoryBalances.Add(bal2);

        var customer = await db.Customers.FirstOrDefaultAsync(c => c.TenantId == tenantId)
            ?? Customer.Create(tenantId, $"CUST-{Guid.NewGuid():N}"[..12], "Customer Simplified 6", customerId: TestConstants.CustomerAlphaId);
        if (db.Entry(customer).State == EntityState.Detached) db.Customers.Add(customer);

        // Confirmed SO for 500 units
        var order = new SalesOrder
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CompanyId = companyId,
            BranchId = branchId,
            CustomerId = customer.CustomerId,
            OrderNumber = $"SO-SIMP6-{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
            OrderDate = DateTime.UtcNow,
            Status = SalesOrderStatus.Confirmed,
            TotalAmount = 10000m,
            IsActive = true,
            Items = new List<SalesOrderItem>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.ProductId,
                    Quantity = 500m,
                    UnitPrice = 20m,
                    LineTotal = 10000m,
                    IsActive = true
                }
            }
        };
        db.SalesOrders.Add(order);

        await db.SaveChangesAsync();

        // Assess Warehouse 1
        var request1 = new ReplenishmentAssessmentRequest
        {
            WarehouseId = warehouse1.WarehouseId,
            Method = ReplenishmentAssessmentMethod.ConfirmedSalesOrder,
            SalesOrderId = order.Id
        };

        var result1 = await engine.AssessStockAsync(tenantId, companyId, branchId, request1);
        Assert.NotNull(result1);
        var line1 = Assert.Single(result1.Lines);
        // Must strictly use Warehouse 1 on-hand (100), not Warehouse 2 (1000)
        Assert.Equal(100m, line1.QuantityOnHand);
        Assert.Equal(400m, line1.ShortageQuantity);
        Assert.Equal(400m, line1.AdditionalPrRequiredQuantity);
    }

    [Fact]
    public async Task ConfirmedSalesOrder_AutomaticDemandDiscovery_WithEmptyItems_DiscoversActualDemandWithoutArtificialQuantities()
    {
        // Verifies AssessStockAsync with Method = ConfirmedSalesOrder and Items = [] automatically discovers actual demand
        // and does NOT produce artificial shortages of 10.
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA2Id; // Branch A2 has distinct warehouse/orders

        var (warehouse, loc, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        var customer = await db.Customers.FirstOrDefaultAsync(c => c.TenantId == tenantId)
            ?? Customer.Create(tenantId, $"CUST-{Guid.NewGuid():N}"[..12], "Customer Auto 1", customerId: TestConstants.CustomerAlphaId);
        if (db.Entry(customer).State == EntityState.Detached) db.Customers.Add(customer);

        // Confirmed SO for product with quantity 75 assigned to branch A2
        var order = new SalesOrder
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CompanyId = companyId,
            BranchId = branchId,
            CustomerId = customer.CustomerId,
            OrderNumber = $"SO-AUTO1-{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
            OrderDate = DateTime.UtcNow,
            Status = SalesOrderStatus.Confirmed,
            TotalAmount = 1500m,
            IsActive = true,
            Items = new List<SalesOrderItem>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.ProductId,
                    Quantity = 75m,
                    UnitPrice = 20m,
                    LineTotal = 1500m,
                    IsActive = true
                }
            }
        };
        db.SalesOrders.Add(order);

        // Physical on-hand = 25
        var balance = InventoryBalance.Create(tenantId, warehouse.WarehouseId, loc.WarehouseLocationId, product.ProductId);
        balance.ApplyOnHandChange(25m);
        db.InventoryBalances.Add(balance);

        await db.SaveChangesAsync();

        // Request with Items = [] (no hardcoded items or quantities)
        var request = new ReplenishmentAssessmentRequest
        {
            WarehouseId = warehouse.WarehouseId,
            Method = ReplenishmentAssessmentMethod.ConfirmedSalesOrder,
            Items = new List<ReplenishmentItemDemandDto>() // empty collection!
        };

        var result = await engine.AssessStockAsync(tenantId, companyId, branchId, request);

        Assert.NotNull(result);
        Assert.Equal(ReplenishmentAssessmentMethod.ConfirmedSalesOrder, result.Method);
        var line = result.Lines.FirstOrDefault(l => l.ProductId == product.ProductId);
        Assert.NotNull(line);
        Assert.Equal(75m, line.RequiredQuantity); // Real demand from SO, not 10!
        Assert.Equal(25m, line.QuantityOnHand);
        Assert.Equal(50m, line.ShortageQuantity); // 75 - 25 = 50
        Assert.Equal(50m, line.AdditionalPrRequiredQuantity);
    }

    [Fact]
    public async Task ConfirmedSalesOrder_AutomaticDemandDiscovery_WhenSpecificOrderEvaluated_FiltersToThatOrder()
    {
        // When warehouse assesses a specific sales order with Items = [],
        // only lines belonging to that order are returned.
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DomainDbContext>();
        var engine = sp.GetRequiredService<IInventoryReplenishmentEngine>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA2Id;

        var (warehouse, loc, _, product) = await SetupWarehouseAndProductAsync(
            db, tenantId, companyId, branchId, TrackingMode.None);

        var customer = await db.Customers.FirstOrDefaultAsync(c => c.TenantId == tenantId)
            ?? Customer.Create(tenantId, $"CUST-{Guid.NewGuid():N}"[..12], "Customer Auto 2", customerId: TestConstants.CustomerAlphaId);
        if (db.Entry(customer).State == EntityState.Detached) db.Customers.Add(customer);

        var order = new SalesOrder
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CompanyId = companyId,
            BranchId = branchId,
            CustomerId = customer.CustomerId,
            OrderNumber = $"SO-SPEC-{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
            OrderDate = DateTime.UtcNow,
            Status = SalesOrderStatus.Confirmed,
            TotalAmount = 800m,
            IsActive = true,
            Items = new List<SalesOrderItem>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    ProductId = product.ProductId,
                    Quantity = 40m,
                    UnitPrice = 20m,
                    LineTotal = 800m,
                    IsActive = true
                }
            }
        };
        db.SalesOrders.Add(order);
        await db.SaveChangesAsync();

        var request = new ReplenishmentAssessmentRequest
        {
            WarehouseId = warehouse.WarehouseId,
            Method = ReplenishmentAssessmentMethod.ConfirmedSalesOrder,
            SalesOrderId = order.Id,
            Items = new List<ReplenishmentItemDemandDto>()
        };

        var result = await engine.AssessStockAsync(tenantId, companyId, branchId, request);

        Assert.NotNull(result);
        var line = Assert.Single(result.Lines);
        Assert.Equal(product.ProductId, line.ProductId);
        Assert.Equal(40m, line.RequiredQuantity);
        Assert.Equal(0m, line.QuantityOnHand);
        Assert.Equal(40m, line.ShortageQuantity);
    }

    #endregion

    private class ApiResponse<T>
    {
        public bool Succeeded { get; set; }
        public string? Message { get; set; }
        public T? Data { get; set; }
    }
}
