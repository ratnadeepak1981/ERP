using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Domain.Features.Inventory.Putaway;
using Domain.Features.MasterData.Product;
using Domain.Features.Procurement.GoodsReceiptNote;
using Domain.Features.Procurement.PurchaseOrder;
using Domain.Infrastructure.Persistence;
using ERP.Domain.Features.Inventory;
using ERP.Domain.Features.MasterData.Warehouse;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ERP.SecurityTests.Inventory;

/// <summary>
/// Regression coverage for GRN lines that contain the same product split across
/// multiple batches. Put-away must match the exact source line and never fall back
/// to a same-product row belonging to a different batch.
/// </summary>
public class GrnBatchSplitPutawayTests : IClassFixture<TestSecurityFixture>
{
    private const decimal BatchAQuantity = 6m;
    private const decimal BatchBQuantity = 4m;

    private readonly TestSecurityFixture _fixture;

    public GrnBatchSplitPutawayTests(TestSecurityFixture fixture)
    {
        _fixture = fixture;
        _fixture.EnsureDatabasesInitialized();
    }

    [Fact]
    public async Task CreateDraft_WithExplicitSourceLineIds_SelectsExactBatchAndRejectsExcessQuantities()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var putawayService = sp.GetRequiredService<IPutawayService>();
        var scenario = await CreateBatchSplitScenarioAsync(sp);

        var eligible = await putawayService.GetEligibleReceiptLinesAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            PutawaySourceDocumentType.GoodsReceipt, scenario.Grn.GoodsReceiptNoteId);

        Assert.Equal(2, eligible.Count);
        var eligibleA = eligible.Single(l => l.SourceDocumentLineId == scenario.LineA.GoodsReceiptNoteLineId);
        var eligibleB = eligible.Single(l => l.SourceDocumentLineId == scenario.LineB!.GoodsReceiptNoteLineId);
        Assert.Equal(BatchAQuantity, eligibleA.OutstandingQuantity);
        Assert.Equal(scenario.BatchA, eligibleA.BatchNumber);
        Assert.Equal(BatchBQuantity, eligibleB.OutstandingQuantity);
        Assert.Equal(scenario.BatchB, eligibleB.BatchNumber);

        // 6 against Batch A is allowed.
        var draftA6 = await putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, scenario.LineA.GoodsReceiptNoteLineId, BatchAQuantity, scenario.BinA)));
        Assert.Equal(scenario.BatchA, draftA6.Lines.Single().BatchNumber);
        Assert.Equal(scenario.LineA.GoodsReceiptNoteLineId, draftA6.Lines.Single().SourceDocumentLineId);

        // 7 against Batch A exceeds its outstanding quantity.
        await Assert.ThrowsAsync<InvalidOperationException>(() => putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, scenario.LineA.GoodsReceiptNoteLineId, BatchAQuantity + 1m, scenario.BinA))));

        // 4 against Batch B is allowed and must resolve to Batch B, not Batch A.
        var draftB4 = await putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, scenario.LineB!.GoodsReceiptNoteLineId, BatchBQuantity, scenario.BinB)));
        Assert.Equal(scenario.BatchB, draftB4.Lines.Single().BatchNumber);
        Assert.Equal(scenario.LineB.GoodsReceiptNoteLineId, draftB4.Lines.Single().SourceDocumentLineId);

        // 5 against Batch B exceeds its outstanding quantity.
        await Assert.ThrowsAsync<InvalidOperationException>(() => putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, scenario.LineB.GoodsReceiptNoteLineId, BatchBQuantity + 1m, scenario.BinB))));

        // 4 against Batch A must select Batch A, not Batch B.
        var draftA4 = await putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, scenario.LineA.GoodsReceiptNoteLineId, BatchBQuantity, scenario.BinA)));
        Assert.Equal(scenario.BatchA, draftA4.Lines.Single().BatchNumber);
        Assert.Equal(scenario.LineA.GoodsReceiptNoteLineId, draftA4.Lines.Single().SourceDocumentLineId);
    }

    [Fact]
    public async Task CreateDraft_MissingSourceLineId_WithTwoSameProductRows_IsRejectedAsAmbiguous()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var putawayService = sp.GetRequiredService<IPutawayService>();
        var scenario = await CreateBatchSplitScenarioAsync(sp);

        var ambiguous = await Assert.ThrowsAsync<InvalidOperationException>(() => putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, sourceDocumentLineId: null, 1m, scenario.BinA))));
        Assert.Contains("ambiguous", ambiguous.Message);

        var invalid = await Assert.ThrowsAsync<InvalidOperationException>(() => putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, Guid.NewGuid(), 1m, scenario.BinA))));
        Assert.Contains("not part of the eligible source receipt", invalid.Message);
    }

    [Fact]
    public async Task CreateDraft_MissingSourceLineId_WithSingleEligibleRow_UsesThatRow()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var putawayService = sp.GetRequiredService<IPutawayService>();
        var scenario = await CreateBatchSplitScenarioAsync(sp, includeBatchB: false);

        var draft = await putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, sourceDocumentLineId: null, BatchAQuantity, scenario.BinA)));

        var line = draft.Lines.Single();
        Assert.Equal(scenario.LineA.GoodsReceiptNoteLineId, line.SourceDocumentLineId);
        Assert.Equal(scenario.BatchA, line.BatchNumber);
    }

    [Fact]
    public async Task CreateDraft_MultipleRequestsAgainstSameSourceLine_ExceedingOutstandingIsRejected()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var putawayService = sp.GetRequiredService<IPutawayService>();
        var scenario = await CreateBatchSplitScenarioAsync(sp);

        await Assert.ThrowsAsync<InvalidOperationException>(() => putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(
                scenario,
                BuildLine(scenario, scenario.LineA.GoodsReceiptNoteLineId, 4m, scenario.BinA),
                BuildLine(scenario, scenario.LineA.GoodsReceiptNoteLineId, 3m, scenario.BinA))));

        var draft = await putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(
                scenario,
                BuildLine(scenario, scenario.LineA.GoodsReceiptNoteLineId, 3m, scenario.BinA),
                BuildLine(scenario, scenario.LineA.GoodsReceiptNoteLineId, 3m, scenario.BinA)));

        Assert.Equal(2, draft.Lines.Count);
        Assert.All(draft.Lines, l => Assert.Equal(scenario.BatchA, l.BatchNumber));
        Assert.All(draft.Lines, l => Assert.Equal(scenario.LineA.GoodsReceiptNoteLineId, l.SourceDocumentLineId));
    }

    [Fact]
    public async Task UpdateDraft_WithExplicitSourceLineIds_UsesExactRowAndValidatesOutstanding()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var putawayService = sp.GetRequiredService<IPutawayService>();
        var scenario = await CreateBatchSplitScenarioAsync(sp);

        var draft = await putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, scenario.LineA.GoodsReceiptNoteLineId, BatchAQuantity, scenario.BinA)));

        var updated = await putawayService.UpdateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId, draft.PutawayId,
            new UpdatePutawayDraftRequest
            {
                Lines = new List<CreatePutawayLineRequest>
                {
                    BuildLine(scenario, scenario.LineB!.GoodsReceiptNoteLineId, BatchBQuantity, scenario.BinB)
                }
            });

        var updatedLine = updated.Lines.Single();
        Assert.Equal(scenario.LineB.GoodsReceiptNoteLineId, updatedLine.SourceDocumentLineId);
        Assert.Equal(scenario.BatchB, updatedLine.BatchNumber);

        await Assert.ThrowsAsync<InvalidOperationException>(() => putawayService.UpdateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId, draft.PutawayId,
            new UpdatePutawayDraftRequest
            {
                Lines = new List<CreatePutawayLineRequest>
                {
                    BuildLine(scenario, scenario.LineA.GoodsReceiptNoteLineId, BatchAQuantity + 1m, scenario.BinA)
                }
            }));
    }

    [Fact]
    public async Task ConfirmPutaway_BatchSplit_PostsCorrectBatchIdentityAndBalances_AndPreventsDuplicates()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var putawayService = sp.GetRequiredService<IPutawayService>();
        var postingService = sp.GetRequiredService<IInventoryPostingService>();
        var db = sp.GetRequiredService<DomainDbContext>();
        var scenario = await CreateBatchSplitScenarioAsync(sp);

        var draftA = await putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, scenario.LineA.GoodsReceiptNoteLineId, BatchAQuantity, scenario.BinA)));
        var draftB = await putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, scenario.LineB!.GoodsReceiptNoteLineId, BatchBQuantity, scenario.BinB)));

        var confirmedA = await putawayService.ConfirmPutawayAsync(scenario.TenantId, scenario.CompanyId, scenario.BranchId, draftA.PutawayId);
        var confirmedB = await putawayService.ConfirmPutawayAsync(scenario.TenantId, scenario.CompanyId, scenario.BranchId, draftB.PutawayId);
        Assert.Equal(PutawayStatus.Completed, confirmedA.Status);
        Assert.Equal(PutawayStatus.Completed, confirmedB.Status);

        // Batch balances: staging is emptied per batch and each destination bin receives only its batch.
        var stagingA = await postingService.GetBalanceAsync(scenario.TenantId, scenario.Staging.WarehouseLocationId, scenario.Product.ProductId, scenario.BatchA);
        var stagingB = await postingService.GetBalanceAsync(scenario.TenantId, scenario.Staging.WarehouseLocationId, scenario.Product.ProductId, scenario.BatchB);
        var binABatchA = await postingService.GetBalanceAsync(scenario.TenantId, scenario.BinA.WarehouseLocationId, scenario.Product.ProductId, scenario.BatchA);
        var binABatchB = await postingService.GetBalanceAsync(scenario.TenantId, scenario.BinA.WarehouseLocationId, scenario.Product.ProductId, scenario.BatchB);
        var binBBatchA = await postingService.GetBalanceAsync(scenario.TenantId, scenario.BinB.WarehouseLocationId, scenario.Product.ProductId, scenario.BatchA);
        var binBBatchB = await postingService.GetBalanceAsync(scenario.TenantId, scenario.BinB.WarehouseLocationId, scenario.Product.ProductId, scenario.BatchB);

        Assert.Equal(0m, stagingA?.QuantityOnHand ?? 0m);
        Assert.Equal(0m, stagingB?.QuantityOnHand ?? 0m);
        Assert.Equal(BatchAQuantity, binABatchA?.QuantityOnHand ?? 0m);
        Assert.Equal(0m, binABatchB?.QuantityOnHand ?? 0m);
        Assert.Equal(0m, binBBatchA?.QuantityOnHand ?? 0m);
        Assert.Equal(BatchBQuantity, binBBatchB?.QuantityOnHand ?? 0m);

        // Persisted put-away lines keep the exact GRN source line, batch and expiry.
        var persistedA = await db.Putaways.Include(p => p.Lines)
            .FirstAsync(p => p.PutawayId == draftA.PutawayId);
        var persistedLineA = persistedA.Lines.Single();
        Assert.Equal(scenario.LineA.GoodsReceiptNoteLineId, persistedLineA.SourceDocumentLineId);
        Assert.Equal(scenario.BatchA, persistedLineA.BatchNumber);
        Assert.Equal(scenario.ExpiryA.Date, persistedLineA.ExpiryDate?.Date);

        var persistedB = await db.Putaways.Include(p => p.Lines)
            .FirstAsync(p => p.PutawayId == draftB.PutawayId);
        var persistedLineB = persistedB.Lines.Single();
        Assert.Equal(scenario.LineB.GoodsReceiptNoteLineId, persistedLineB.SourceDocumentLineId);
        Assert.Equal(scenario.BatchB, persistedLineB.BatchNumber);
        Assert.Equal(scenario.ExpiryB.Date, persistedLineB.ExpiryDate?.Date);

        // Stock ledger inflows carry the correct batch, destination bin and expiry.
        var inflows = await db.InventoryTransactions
            .Where(t => t.TenantId == scenario.TenantId &&
                        t.ProductId == scenario.Product.ProductId &&
                        t.MovementType == InventoryMovementType.InternalTransferIn)
            .ToListAsync();

        Assert.Equal(2, inflows.Count);
        Assert.Contains(inflows, t =>
            t.BatchNumber == scenario.BatchA &&
            t.WarehouseLocationId == scenario.BinA.WarehouseLocationId &&
            t.Quantity == BatchAQuantity &&
            t.ExpiryDate.HasValue &&
            t.ExpiryDate.Value.Date == scenario.ExpiryA.Date);
        Assert.Contains(inflows, t =>
            t.BatchNumber == scenario.BatchB &&
            t.WarehouseLocationId == scenario.BinB.WarehouseLocationId &&
            t.Quantity == BatchBQuantity &&
            t.ExpiryDate.HasValue &&
            t.ExpiryDate.Value.Date == scenario.ExpiryB.Date);

        // Re-confirming a completed put-away must not post duplicate inventory.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            putawayService.ConfirmPutawayAsync(scenario.TenantId, scenario.CompanyId, scenario.BranchId, draftA.PutawayId));

        var inflowCountAfterRepeat = await db.InventoryTransactions
            .CountAsync(t => t.TenantId == scenario.TenantId &&
                             t.ProductId == scenario.Product.ProductId &&
                             t.MovementType == InventoryMovementType.InternalTransferIn);
        Assert.Equal(2, inflowCountAfterRepeat);

        // Fully put-away GRN lines now have zero outstanding quantity.
        var eligibleAfter = await putawayService.GetEligibleReceiptLinesAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            PutawaySourceDocumentType.GoodsReceipt, scenario.Grn.GoodsReceiptNoteId);
        Assert.Equal(0m, eligibleAfter.Single(l => l.SourceDocumentLineId == scenario.LineA.GoodsReceiptNoteLineId).OutstandingQuantity);
        Assert.Equal(0m, eligibleAfter.Single(l => l.SourceDocumentLineId == scenario.LineB.GoodsReceiptNoteLineId).OutstandingQuantity);

        await Assert.ThrowsAsync<InvalidOperationException>(() => putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, scenario.LineA.GoodsReceiptNoteLineId, 1m, scenario.BinA))));
    }

    [Fact]
    public async Task PartialPutaway_BatchSplit_KeepsIndependentOutstandingPerSourceLine()
    {
        using var scope = _fixture.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var putawayService = sp.GetRequiredService<IPutawayService>();
        var postingService = sp.GetRequiredService<IInventoryPostingService>();
        var scenario = await CreateBatchSplitScenarioAsync(sp);

        // Batch A: put away 3 of 6 -> remaining 3.
        var draftA = await putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, scenario.LineA.GoodsReceiptNoteLineId, 3m, scenario.BinA)));
        await putawayService.ConfirmPutawayAsync(scenario.TenantId, scenario.CompanyId, scenario.BranchId, draftA.PutawayId);

        // Batch B: put away 2 of 4 -> remaining 2.
        var draftB = await putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, scenario.LineB!.GoodsReceiptNoteLineId, 2m, scenario.BinB)));
        await putawayService.ConfirmPutawayAsync(scenario.TenantId, scenario.CompanyId, scenario.BranchId, draftB.PutawayId);

        var eligible = await putawayService.GetEligibleReceiptLinesAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            PutawaySourceDocumentType.GoodsReceipt, scenario.Grn.GoodsReceiptNoteId);

        var eligibleA = eligible.Single(l => l.SourceDocumentLineId == scenario.LineA.GoodsReceiptNoteLineId);
        var eligibleB = eligible.Single(l => l.SourceDocumentLineId == scenario.LineB.GoodsReceiptNoteLineId);
        Assert.Equal(3m, eligibleA.PreviouslyPutawayQuantity);
        Assert.Equal(3m, eligibleA.OutstandingQuantity);
        Assert.Equal(scenario.BatchA, eligibleA.BatchNumber);
        Assert.Equal(2m, eligibleB.PreviouslyPutawayQuantity);
        Assert.Equal(2m, eligibleB.OutstandingQuantity);
        Assert.Equal(scenario.BatchB, eligibleB.BatchNumber);

        var stagingA = await postingService.GetBalanceAsync(scenario.TenantId, scenario.Staging.WarehouseLocationId, scenario.Product.ProductId, scenario.BatchA);
        var stagingB = await postingService.GetBalanceAsync(scenario.TenantId, scenario.Staging.WarehouseLocationId, scenario.Product.ProductId, scenario.BatchB);
        var binABatchA = await postingService.GetBalanceAsync(scenario.TenantId, scenario.BinA.WarehouseLocationId, scenario.Product.ProductId, scenario.BatchA);
        var binBBatchB = await postingService.GetBalanceAsync(scenario.TenantId, scenario.BinB.WarehouseLocationId, scenario.Product.ProductId, scenario.BatchB);

        Assert.Equal(3m, stagingA?.QuantityOnHand ?? 0m);
        Assert.Equal(2m, stagingB?.QuantityOnHand ?? 0m);
        Assert.Equal(3m, binABatchA?.QuantityOnHand ?? 0m);
        Assert.Equal(2m, binBBatchB?.QuantityOnHand ?? 0m);

        // The remaining quantities can still be put away against the exact rows.
        var remainingA = await putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, scenario.LineA.GoodsReceiptNoteLineId, 3m, scenario.BinA)));
        var remainingB = await putawayService.CreateDraftAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            BuildDraftRequest(scenario, BuildLine(scenario, scenario.LineB.GoodsReceiptNoteLineId, 2m, scenario.BinB)));
        await putawayService.ConfirmPutawayAsync(scenario.TenantId, scenario.CompanyId, scenario.BranchId, remainingA.PutawayId);
        await putawayService.ConfirmPutawayAsync(scenario.TenantId, scenario.CompanyId, scenario.BranchId, remainingB.PutawayId);

        var eligibleAfter = await putawayService.GetEligibleReceiptLinesAsync(
            scenario.TenantId, scenario.CompanyId, scenario.BranchId,
            PutawaySourceDocumentType.GoodsReceipt, scenario.Grn.GoodsReceiptNoteId);
        Assert.Equal(0m, eligibleAfter.Single(l => l.SourceDocumentLineId == scenario.LineA.GoodsReceiptNoteLineId).OutstandingQuantity);
        Assert.Equal(0m, eligibleAfter.Single(l => l.SourceDocumentLineId == scenario.LineB.GoodsReceiptNoteLineId).OutstandingQuantity);
    }

    private static CreatePutawayDraftRequest BuildDraftRequest(
        BatchSplitScenario scenario,
        params CreatePutawayLineRequest[] lines)
    {
        return new CreatePutawayDraftRequest
        {
            SourceDocumentType = PutawaySourceDocumentType.GoodsReceipt,
            SourceDocumentId = scenario.Grn.GoodsReceiptNoteId,
            SourceDocumentNumber = scenario.Grn.GrnNumber,
            WarehouseId = scenario.Warehouse.WarehouseId,
            PutawayDate = DateTime.UtcNow,
            Lines = lines.ToList()
        };
    }

    private static CreatePutawayLineRequest BuildLine(
        BatchSplitScenario scenario,
        Guid? sourceDocumentLineId,
        decimal quantity,
        WarehouseLocation destination)
    {
        return new CreatePutawayLineRequest
        {
            SourceDocumentLineId = sourceDocumentLineId,
            ProductId = scenario.Product.ProductId,
            SourceWarehouseLocationId = scenario.Staging.WarehouseLocationId,
            ReceivedQuantity = BatchAQuantity + BatchBQuantity,
            PutawayQuantity = quantity,
            DestinationWarehouseLocationId = destination.WarehouseLocationId
        };
    }

    private static async Task<BatchSplitScenario> CreateBatchSplitScenarioAsync(
        IServiceProvider serviceProvider,
        bool includeBatchB = true)
    {
        var db = serviceProvider.GetRequiredService<DomainDbContext>();
        var postingService = serviceProvider.GetRequiredService<IInventoryPostingService>();

        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;

        var uomPcs = await db.UnitsOfMeasure.FirstAsync(u => u.TenantId == tenantId && u.Code == "PCS");
        var category = await db.Categories.FirstAsync(c => c.TenantId == tenantId && c.IsActive);
        var supplier = await db.Suppliers.FirstOrDefaultAsync(s => s.TenantId == tenantId);

        string uid = Guid.NewGuid().ToString("N")[..8];

        var product = Product.Create(
            tenantId,
            $"PRD_BSPLIT_{uid}",
            $"Batch Split Product {uid}",
            category.CategoryId,
            unitOfMeasure: "PCS",
            unitOfMeasureId: uomPcs.UnitOfMeasureId,
            isPurchasable: true,
            isSellable: true,
            isStockTracked: true,
            productType: ProductType.StockItem,
            trackingMode: TrackingMode.Batch);
        await db.Products.AddAsync(product);

        var warehouse = await CreateTestWarehouseAsync(db, tenantId);
        var staging = await CreateTestLocationAsync(db, tenantId, warehouse.WarehouseId, "STAGE_SPLIT");
        var binA = await CreateTestLocationAsync(db, tenantId, warehouse.WarehouseId, "BIN_SPLIT_A");
        var binB = await CreateTestLocationAsync(db, tenantId, warehouse.WarehouseId, "BIN_SPLIT_B");
        await db.SaveChangesAsync();

        var po = PurchaseOrder.Create(tenantId, companyId, branchId, $"PO-SPLIT-{uid}", DateTime.UtcNow, supplier?.SupplierId);
        var poItemA = new PurchaseOrderItem
        {
            Id = Guid.NewGuid(),
            PurchaseOrderId = po.Id,
            ProductId = product.ProductId,
            Quantity = BatchAQuantity,
            UnitPrice = 10m,
            UnitOfMeasureId = uomPcs.UnitOfMeasureId
        };
        po.Items.Add(poItemA);

        PurchaseOrderItem? poItemB = null;
        if (includeBatchB)
        {
            poItemB = new PurchaseOrderItem
            {
                Id = Guid.NewGuid(),
                PurchaseOrderId = po.Id,
                ProductId = product.ProductId,
                Quantity = BatchBQuantity,
                UnitPrice = 10m,
                UnitOfMeasureId = uomPcs.UnitOfMeasureId
            };
            po.Items.Add(poItemB);
        }

        await db.PurchaseOrders.AddAsync(po);
        await db.SaveChangesAsync();

        var grn = GoodsReceiptNote.Create(tenantId, companyId, branchId, po.Id, $"GRN-SPLIT-{uid}");
        grn.Status = GoodsReceiptNoteStatus.Confirmed;

        string batchA = $"BATCH-A-{uid}";
        string batchB = $"BATCH-B-{uid}";
        var expiryA = DateTime.UtcNow.AddMonths(6).Date;
        var expiryB = DateTime.UtcNow.AddMonths(12).Date;

        var lineA = GoodsReceiptNoteLine.Create(
            grn.GoodsReceiptNoteId,
            poItemA.Id,
            product.ProductId,
            warehouse.WarehouseId,
            staging.WarehouseLocationId,
            quantityReceived: BatchAQuantity,
            unitCost: 10m,
            unitOfMeasureId: uomPcs.UnitOfMeasureId,
            batchNumber: batchA,
            expiryDate: expiryA);
        grn.Lines.Add(lineA);

        GoodsReceiptNoteLine? lineB = null;
        if (includeBatchB)
        {
            lineB = GoodsReceiptNoteLine.Create(
                grn.GoodsReceiptNoteId,
                poItemB!.Id,
                product.ProductId,
                warehouse.WarehouseId,
                staging.WarehouseLocationId,
                quantityReceived: BatchBQuantity,
                unitCost: 10m,
                unitOfMeasureId: uomPcs.UnitOfMeasureId,
                batchNumber: batchB,
                expiryDate: expiryB);
            grn.Lines.Add(lineB);
        }

        await db.GoodsReceiptNotes.AddAsync(grn);
        await db.SaveChangesAsync();

        await postingService.PostMovementAsync(tenantId, new PostInventoryMovementRequest
        {
            MovementType = InventoryMovementType.GoodsReceipt,
            SourceDocumentType = SourceDocumentType.GoodsReceiptNote,
            SourceDocumentId = grn.GoodsReceiptNoteId,
            SourceDocumentLineId = lineA.GoodsReceiptNoteLineId,
            MovementSequence = 1,
            ProductId = product.ProductId,
            WarehouseId = warehouse.WarehouseId,
            WarehouseLocationId = staging.WarehouseLocationId,
            Quantity = BatchAQuantity,
            UnitCost = 10m,
            UnitOfMeasureId = uomPcs.UnitOfMeasureId,
            BatchNumber = batchA,
            ExpiryDate = expiryA,
            TransactionDate = DateTime.UtcNow
        });

        if (lineB != null)
        {
            await postingService.PostMovementAsync(tenantId, new PostInventoryMovementRequest
            {
                MovementType = InventoryMovementType.GoodsReceipt,
                SourceDocumentType = SourceDocumentType.GoodsReceiptNote,
                SourceDocumentId = grn.GoodsReceiptNoteId,
                SourceDocumentLineId = lineB.GoodsReceiptNoteLineId,
                MovementSequence = 2,
                ProductId = product.ProductId,
                WarehouseId = warehouse.WarehouseId,
                WarehouseLocationId = staging.WarehouseLocationId,
                Quantity = BatchBQuantity,
                UnitCost = 10m,
                UnitOfMeasureId = uomPcs.UnitOfMeasureId,
                BatchNumber = batchB,
                ExpiryDate = expiryB,
                TransactionDate = DateTime.UtcNow
            });
        }

        return new BatchSplitScenario(
            tenantId, companyId, branchId,
            warehouse, staging, binA, binB,
            product, grn, lineA, lineB,
            batchA, batchB, expiryA, expiryB);
    }

    private static async Task<Warehouse> CreateTestWarehouseAsync(DomainDbContext db, Guid tenantId)
    {
        string code = $"WH_{Guid.NewGuid():N}"[..18];
        var wh = Warehouse.Create(tenantId, code, $"Warehouse_{code}", city: "Colombo");
        await db.Warehouses.AddAsync(wh);
        await db.SaveChangesAsync();
        return wh;
    }

    private static async Task<WarehouseLocation> CreateTestLocationAsync(
        DomainDbContext db,
        Guid tenantId,
        Guid warehouseId,
        string prefix)
    {
        string code = $"{prefix}_{Guid.NewGuid():N}"[..18];
        var loc = WarehouseLocation.Create(
            tenantId,
            warehouseId,
            warehouseZoneId: null,
            locationCode: code,
            locationName: $"Location {code}");
        await db.WarehouseLocations.AddAsync(loc);
        await db.SaveChangesAsync();
        return loc;
    }

    private sealed record BatchSplitScenario(
        Guid TenantId,
        Guid CompanyId,
        Guid BranchId,
        Warehouse Warehouse,
        WarehouseLocation Staging,
        WarehouseLocation BinA,
        WarehouseLocation BinB,
        Product Product,
        GoodsReceiptNote Grn,
        GoodsReceiptNoteLine LineA,
        GoodsReceiptNoteLine? LineB,
        string BatchA,
        string BatchB,
        DateTime ExpiryA,
        DateTime ExpiryB);
}
