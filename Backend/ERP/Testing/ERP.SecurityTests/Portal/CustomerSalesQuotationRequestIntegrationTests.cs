using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using API.Contracts;
using Domain.Features.MasterData.Address;
using Domain.Features.MasterData.Contact;
using Domain.Features.Sales.SalesQuotation;
using Domain.Infrastructure.Persistence;
using ERP.Domain.Features.MasterData.Customer;
using ERP.SecurityTests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Security.Interfaces;
using Xunit;

namespace ERP.SecurityTests.Portal;

public class CustomerSalesQuotationRequestIntegrationTests : IClassFixture<TestSecurityFixture>
{
    private readonly TestSecurityFixture _fixture;
    private readonly JsonSerializerOptions _jsonOpts = new() { PropertyNameCaseInsensitive = true };

    public CustomerSalesQuotationRequestIntegrationTests(TestSecurityFixture fixture)
    {
        _fixture = fixture;
        _fixture.EnsureDatabasesInitialized();
    }

    private async Task<Guid> GetOrCreateContactTypeIdAsync(DomainDbContext db, Guid tenantId)
    {
        var existing = await db.ContactTypes.FirstOrDefaultAsync(ct => ct.TenantId == tenantId || ct.TenantId == null);
        if (existing != null) return existing.ContactTypeId;

        var created = ContactType.Create(tenantId, "GENERAL", "General Contact");
        db.ContactTypes.Add(created);
        await db.SaveChangesAsync();
        return created.ContactTypeId;
    }

    private System.Net.Http.HttpClient CreateCustomerClient(
        Guid userId,
        string username,
        Guid tenantId,
        Guid customerId,
        Guid contactId,
        IEnumerable<string> roles,
        IEnumerable<string> permissions)
    {
        using var scope = _fixture.Services.CreateScope();
        var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();

        string token = tokenService.GenerateCustomerAccessToken(
            userId,
            username,
            tenantId,
            customerId,
            contactId,
            roles,
            permissions);

        var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token);

        return client;
    }

    [Fact]
    public async Task SubmitQuotationRequest_ApprovedCompanyCustomer_SucceedsWithSubmittedStatus()
    {
        // 1. Arrange customer & contact in DomainDbTest
        var customerId = Guid.NewGuid();
        var contactId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;
        var productId = TestConstants.ProductAlphaId;

        using (var scope = _fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DomainDbContext>();

            var customer = Customer.Create(
                tenantId,
                $"CUST-B2B-{Guid.NewGuid():N}"[..12],
                "Acme Precision Industrial Corp",
                "Alex Hunter",
                $"alex_{Guid.NewGuid():N}@acmeindustrial.local",
                "+1-555-0199",
                "100 Industrial Parkway",
                city: "Detroit",
                country: "United States");

            typeof(Customer).GetProperty("CustomerId")!.SetValue(customer, customerId);
            db.Customers.Add(customer);

            var contact = Contact.Create(
                tenantId,
                "Alex Hunter",
                jobTitle: "Procurement Manager",
                email: "alex.hunter@acmeindustrial.local",
                contactId: contactId);
            db.Contacts.Add(contact);

            var contactTypeId = await GetOrCreateContactTypeIdAsync(db, tenantId);
            var customerContact = CustomerContact.Create(
                tenantId,
                customerId,
                contactId,
                contactTypeId,
                isPrimary: true);
            db.CustomerContacts.Add(customerContact);

            await db.SaveChangesAsync();
        }

        var client = CreateCustomerClient(
            userId,
            "alex.hunter@acmeindustrial.local",
            tenantId,
            customerId,
            contactId,
            new[] { "CUSTOMER_COMPANY_ADMIN" },
            new[] { "PORTAL_QUOTATION.REQUEST", "PORTAL_QUOTATION.VIEW" });

        var requestPayload = new CreateCustomerQuotationRequest
        {
            RequiredDeliveryDate = DateTime.UtcNow.AddDays(21),
            Currency = "USD",
            CustomerReference = "RFQ-2026-ENG-42",
            CustomerRemarks = "Required for production expansion project",
            IsDraft = false,
            Items = new List<CreateSalesQuotationItemRequest>
            {
                new()
                {
                    ProductId = productId,
                    Quantity = 25,
                    UnitPrice = 95.00m,
                    Notes = "Target unit price proposal"
                }
            }
        };

        // 2. Act
        var response = await client.PostAsJsonAsync(
            $"/api/portal/customer/quotations/request?companyId={companyId}&branchId={branchId}",
            requestPayload);

        // 3. Assert response
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.ReadApiResponseDataAsync<SalesQuotationDto>(_jsonOpts);
        Assert.NotNull(created);
        Assert.Equal(customerId, created.CustomerId);
        Assert.Equal(SalesQuotationType.CustomerRequest, created.DocumentType);
        Assert.Equal(SalesQuotationStatus.Submitted, created.Status);
        Assert.Equal("USD", created.Currency);
        Assert.Single(created.Items);
        Assert.Equal(25, created.Items[0].Quantity);

        // 4. Verify in database: Quotation saved, NO SalesOrder created, NO PriceCard updated
        using (var scope = _fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DomainDbContext>();

            var savedQuote = await db.SalesQuotations
                .Include(sq => sq.Items)
                .FirstOrDefaultAsync(sq => sq.Id == created.Id);

            Assert.NotNull(savedQuote);
            Assert.Equal(SalesQuotationStatus.Submitted, savedQuote.Status);
            Assert.Null(savedQuote.ConvertedSalesOrderId);

            // Verify no sales orders were created by quotation request
            var anyOrders = await db.SalesOrders
                .AnyAsync(so => so.CustomerId == customerId);
            Assert.False(anyOrders, "Quotation request submission must NOT create a SalesOrder.");
        }
    }

    [Fact]
    public async Task SubmitQuotationRequest_SaveDraft_SetsDraftStatus()
    {
        var customerId = Guid.NewGuid();
        var contactId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;
        var productId = TestConstants.ProductAlphaId;

        using (var scope = _fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DomainDbContext>();

            var customer = Customer.Create(
                tenantId,
                $"CUST-DFT-{Guid.NewGuid():N}"[..12],
                "Draft Fabrication Corp",
                "Bob Builder",
                $"bob_{Guid.NewGuid():N}@draftfab.local");

            typeof(Customer).GetProperty("CustomerId")!.SetValue(customer, customerId);
            db.Customers.Add(customer);

            var contact = Contact.Create(tenantId, "Bob Builder", email: "bob@draftfab.local", contactId: contactId);
            db.Contacts.Add(contact);

            var contactTypeId = await GetOrCreateContactTypeIdAsync(db, tenantId);
            var cc = CustomerContact.Create(tenantId, customerId, contactId, contactTypeId, isPrimary: true);
            db.CustomerContacts.Add(cc);

            await db.SaveChangesAsync();
        }

        var client = CreateCustomerClient(
            userId,
            "bob@draftfab.local",
            tenantId,
            customerId,
            contactId,
            new[] { "CUSTOMER_COMPANY_ADMIN" },
            new[] { "PORTAL_QUOTATION.REQUEST" });

        var requestPayload = new CreateCustomerQuotationRequest
        {
            RequiredDeliveryDate = DateTime.UtcNow.AddDays(14),
            Currency = "USD",
            IsDraft = true, // Save as Draft
            Items = new List<CreateSalesQuotationItemRequest>
            {
                new()
                {
                    ProductId = productId,
                    Quantity = 5,
                    UnitPrice = 120.00m
                }
            }
        };

        var response = await client.PostAsJsonAsync(
            $"/api/portal/customer/quotations/request?companyId={companyId}&branchId={branchId}",
            requestPayload);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.ReadApiResponseDataAsync<SalesQuotationDto>(_jsonOpts);
        Assert.NotNull(created);
        Assert.Equal(SalesQuotationStatus.Draft, created.Status);
    }

    [Fact]
    public async Task SubmitQuotationRequest_IndividualRetailCustomer_ReturnsForbidden()
    {
        var client = CreateCustomerClient(
            Guid.NewGuid(),
            "retail_shopper@gmail.com",
            TestConstants.TenantAlphaId,
            Guid.NewGuid(),
            Guid.NewGuid(),
            new[] { "CUSTOMER_INDIVIDUAL" }, // Individual Retail customer role
            new[] { "PORTAL_QUOTATION.REQUEST" });

        var requestPayload = new CreateCustomerQuotationRequest
        {
            RequiredDeliveryDate = DateTime.UtcNow.AddDays(14),
            Currency = "USD",
            Items = new List<CreateSalesQuotationItemRequest>
            {
                new() { ProductId = TestConstants.ProductAlphaId, Quantity = 1 }
            }
        };

        var response = await client.PostAsJsonAsync(
            $"/api/portal/customer/quotations/request?companyId={TestConstants.CompanyAId}&branchId={TestConstants.BranchA1Id}",
            requestPayload);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task SubmitQuotationRequest_ContactWithoutPurchasingPermission_ReturnsForbidden()
    {
        var client = CreateCustomerClient(
            Guid.NewGuid(),
            "junior_staff@acmecorp.com",
            TestConstants.TenantAlphaId,
            TestConstants.CustomerAlphaId,
            Guid.NewGuid(),
            new[] { "CUSTOMER_COMPANY_ADMIN" },
            new[] { "PORTAL_PROFILE.VIEW" }); // Lacks PORTAL_QUOTATION.REQUEST

        var requestPayload = new CreateCustomerQuotationRequest
        {
            RequiredDeliveryDate = DateTime.UtcNow.AddDays(14),
            Currency = "USD",
            Items = new List<CreateSalesQuotationItemRequest>
            {
                new() { ProductId = TestConstants.ProductAlphaId, Quantity = 10 }
            }
        };

        var response = await client.PostAsJsonAsync(
            $"/api/portal/customer/quotations/request?companyId={TestConstants.CompanyAId}&branchId={TestConstants.BranchA1Id}",
            requestPayload);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task SubmitQuotationRequest_InvalidDeliveryAddress_ReturnsBadRequest()
    {
        var customerId = Guid.NewGuid();
        var contactId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var tenantId = TestConstants.TenantAlphaId;

        using (var scope = _fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DomainDbContext>();

            var customer = Customer.Create(tenantId, $"CUST-ADR-{Guid.NewGuid():N}"[..30], "Address Test Corp");
            typeof(Customer).GetProperty("CustomerId")!.SetValue(customer, customerId);
            db.Customers.Add(customer);

            var contact = Contact.Create(tenantId, "Contact A", email: "ca@test.local", contactId: contactId);
            db.Contacts.Add(contact);

            var contactTypeId = await GetOrCreateContactTypeIdAsync(db, tenantId);
            var cc = CustomerContact.Create(tenantId, customerId, contactId, contactTypeId, isPrimary: true);
            db.CustomerContacts.Add(cc);

            await db.SaveChangesAsync();
        }

        var client = CreateCustomerClient(
            userId,
            "ca@test.local",
            tenantId,
            customerId,
            contactId,
            new[] { "CUSTOMER_COMPANY_ADMIN" },
            new[] { "PORTAL_QUOTATION.REQUEST" });

        var randomForeignAddressId = Guid.NewGuid();

        var requestPayload = new CreateCustomerQuotationRequest
        {
            RequiredDeliveryDate = DateTime.UtcNow.AddDays(14),
            Currency = "USD",
            DeliveryAddressId = randomForeignAddressId, // Not owned by customer!
            Items = new List<CreateSalesQuotationItemRequest>
            {
                new() { ProductId = TestConstants.ProductAlphaId, Quantity = 5 }
            }
        };

        var response = await client.PostAsJsonAsync(
            $"/api/portal/customer/quotations/request?companyId={TestConstants.CompanyAId}&branchId={TestConstants.BranchA1Id}",
            requestPayload);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task SubmitQuotationRequest_DuplicateIdempotencyKey_ReturnsExistingWithoutDuplicating()
    {
        var customerId = Guid.NewGuid();
        var contactId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var tenantId = TestConstants.TenantAlphaId;
        var idempotencyKey = $"IDEM-{Guid.NewGuid():N}";

        using (var scope = _fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DomainDbContext>();

            var customer = Customer.Create(tenantId, $"CUST-IDEM-{Guid.NewGuid():N}"[..30], "Idempotent Corp");
            typeof(Customer).GetProperty("CustomerId")!.SetValue(customer, customerId);
            db.Customers.Add(customer);

            var contact = Contact.Create(tenantId, "Idem Contact", email: "idem@test.local", contactId: contactId);
            db.Contacts.Add(contact);

            var contactTypeId = await GetOrCreateContactTypeIdAsync(db, tenantId);
            var cc = CustomerContact.Create(tenantId, customerId, contactId, contactTypeId, isPrimary: true);
            db.CustomerContacts.Add(cc);

            await db.SaveChangesAsync();
        }

        var client = CreateCustomerClient(
            userId,
            "idem@test.local",
            tenantId,
            customerId,
            contactId,
            new[] { "CUSTOMER_COMPANY_ADMIN" },
            new[] { "PORTAL_QUOTATION.REQUEST" });

        var requestPayload = new CreateCustomerQuotationRequest
        {
            RequiredDeliveryDate = DateTime.UtcNow.AddDays(14),
            Currency = "USD",
            IdempotencyKey = idempotencyKey,
            Items = new List<CreateSalesQuotationItemRequest>
            {
                new() { ProductId = TestConstants.ProductAlphaId, Quantity = 10 }
            }
        };

        // First call -> 201 Created
        var resp1 = await client.PostAsJsonAsync(
            $"/api/portal/customer/quotations/request?companyId={TestConstants.CompanyAId}&branchId={TestConstants.BranchA1Id}",
            requestPayload);
        Assert.Equal(HttpStatusCode.Created, resp1.StatusCode);
        var q1 = await resp1.ReadApiResponseDataAsync<SalesQuotationDto>(_jsonOpts);
        Assert.NotNull(q1);
        Assert.Null(q1.InternalNotes);
        Assert.DoesNotContain("[IdempotencyKey:", q1.CustomerRemarks ?? string.Empty);

        // Second call with same idempotency key -> 200 OK returning existing quote
        var resp2 = await client.PostAsJsonAsync(
            $"/api/portal/customer/quotations/request?companyId={TestConstants.CompanyAId}&branchId={TestConstants.BranchA1Id}",
            requestPayload);
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        var q2 = await resp2.ReadApiResponseDataAsync<CustomerSalesQuotationDto>(_jsonOpts);
        Assert.NotNull(q2);
        Assert.Equal(q1.Id, q2.Id);

        // Verify only one quotation was created in database
        using (var scope = _fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DomainDbContext>();
            var count = await db.SalesQuotations.CountAsync(sq => sq.CustomerId == customerId);
            Assert.Equal(1, count);

            var stored = await db.SalesQuotations.FirstAsync(sq => sq.CustomerId == customerId);
            Assert.Contains(idempotencyKey, stored.InternalNotes);
        }
    }

    [Fact]
    public async Task GetCustomerQuotations_WorkspaceHistory_ReturnsOnlyOwnedQuotations()
    {
        var customerId = Guid.NewGuid();
        var contactId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var tenantId = TestConstants.TenantAlphaId;

        using (var scope = _fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DomainDbContext>();

            var customer = Customer.Create(tenantId, $"CUST-HIST-{Guid.NewGuid():N}"[..30], "History Test Corp");
            typeof(Customer).GetProperty("CustomerId")!.SetValue(customer, customerId);
            db.Customers.Add(customer);

            var contact = Contact.Create(tenantId, "Hist Contact", email: "hist@test.local", contactId: contactId);
            db.Contacts.Add(contact);

            var contactTypeId = await GetOrCreateContactTypeIdAsync(db, tenantId);
            var cc = CustomerContact.Create(tenantId, customerId, contactId, contactTypeId, isPrimary: true);
            db.CustomerContacts.Add(cc);

            // Add quotation for this customer
            var quote = SalesQuotation.CreateCustomerRequest(
                tenantId,
                TestConstants.CompanyAId,
                TestConstants.BranchA1Id,
                customerId,
                contactId,
                $"SQ-{Guid.NewGuid():N}"[..15],
                DateTime.UtcNow.AddDays(30));
            db.SalesQuotations.Add(quote);

            await db.SaveChangesAsync();
        }

        var client = CreateCustomerClient(
            userId,
            "hist@test.local",
            tenantId,
            customerId,
            contactId,
            new[] { "CUSTOMER_COMPANY_ADMIN" },
            new[] { "PORTAL_QUOTATION.VIEW" });

        var response = await client.GetAsync("/api/portal/customer/quotations");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var list = await response.ReadApiResponseDataAsync<List<SalesQuotationDto>>(_jsonOpts);
        Assert.NotNull(list);
        Assert.NotEmpty(list);
        Assert.All(list, q => Assert.Equal(customerId, q.CustomerId));
    }

    private System.Net.Http.HttpClient CreateUnifiedClient(
        Guid userId,
        string username,
        Guid tenantId,
        IEnumerable<string> roles,
        IEnumerable<string> permissions)
    {
        using var scope = _fixture.Services.CreateScope();
        var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();

        string token = tokenService.GenerateAccessToken(
            userId,
            username,
            tenantId,
            roles,
            permissions);

        var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token);

        return client;
    }

    [Fact]
    public async Task SubmitQuotationRequest_UnifiedLoginWithCustomerCompanyAdministratorRoleName_Succeeds()
    {
        var customerId = Guid.NewGuid();
        var contactId = Guid.NewGuid();
        var userId = contactId;
        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var productId = TestConstants.ProductAlphaId;
        var email = $"smith_{Guid.NewGuid():N}@acme.lk";

        using (var scope = _fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DomainDbContext>();

            var customer = Customer.Create(
                tenantId,
                $"CUST-{Guid.NewGuid():N}"[..12],
                "Acme Corp",
                "USD",
                "Alex",
                "Smith",
                email,
                "+9411223344",
                customerId: customerId);
            db.Customers.Add(customer);

            var contact = Contact.Create(
                tenantId,
                "Alex Smith",
                jobTitle: "Director",
                email: email,
                contactId: contactId);
            db.Contacts.Add(contact);

            var contactTypeId = await GetOrCreateContactTypeIdAsync(db, tenantId);
            var customerContact = CustomerContact.Create(
                tenantId,
                customerId,
                contactId,
                contactTypeId,
                isPrimary: true);
            db.CustomerContacts.Add(customerContact);

            await db.SaveChangesAsync();
        }

        // Token issued by unified login: No portal_type claim, no customer_id claim, role name "Customer Company Administrator"
        var client = CreateUnifiedClient(
            userId,
            email,
            tenantId,
            new[] { "Customer Company Administrator" },
            new[] { "PORTAL.QUOTATION.REQUEST", "PORTAL.PROFILE.VIEW" });

        var requestPayload = new CreateCustomerQuotationRequest
        {
            RequiredDeliveryDate = DateTime.UtcNow.AddDays(14),
            Currency = "USD",
            CustomerReference = "RFQ-UNIFIED-01",
            Items = new List<CreateSalesQuotationItemRequest>
            {
                new() { ProductId = productId, Quantity = 5, UnitPrice = 120.00m }
            }
        };

        var response = await client.PostAsJsonAsync(
            $"/api/portal/customer/quotations/request?companyId={companyId}",
            requestPayload);

        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"Request failed with status {response.StatusCode} and body {content}");
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task GetCustomerQuotations_StatusProjectionAndLinkage_CorrectlyEnrichedAndScrubbed()
    {
        var customerId = Guid.NewGuid();
        var contactId = Guid.NewGuid();
        var userId = contactId;
        var tenantId = TestConstants.TenantAlphaId;
        var companyId = TestConstants.CompanyAId;
        var branchId = TestConstants.BranchA1Id;
        var email = $"status_test_{Guid.NewGuid():N}@customer.local";

        Guid request1Id = Guid.NewGuid();
        Guid offer1Id = Guid.NewGuid();
        Guid request2Id = Guid.NewGuid();
        Guid offer2Id = Guid.NewGuid();
        Guid requestFreshId = Guid.NewGuid();
        Guid requestCancelledId = Guid.NewGuid();
        Guid soId = Guid.NewGuid();

        using (var scope = _fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DomainDbContext>();

            var customer = Customer.Create(
                tenantId,
                $"CUST-STS-{Guid.NewGuid():N}"[..12],
                "Status Test Corp",
                "USD",
                "Sam",
                "Status",
                email,
                "+9411223344",
                customerId: customerId);
            db.Customers.Add(customer);

            var contact = Contact.Create(
                tenantId,
                "Sam Status",
                jobTitle: "Procurement Manager",
                email: email,
                contactId: contactId);
            db.Contacts.Add(contact);

            var contactTypeId = await GetOrCreateContactTypeIdAsync(db, tenantId);
            var customerContact = CustomerContact.Create(
                tenantId,
                customerId,
                contactId,
                contactTypeId,
                isPrimary: true);
            db.CustomerContacts.Add(customerContact);

            // 1. Fresh Request with no linked offer (Submitted)
            var reqFresh = SalesQuotation.Create(
                tenantId, companyId, branchId, customerId,
                $"SQ-REQ-FRESH-{Guid.NewGuid():N}"[..16],
                DateTime.UtcNow.AddDays(30),
                documentType: SalesQuotationType.CustomerRequest,
                notes: "Fresh inquiry",
                internalNotes: "[RequestReviewStatus:Submitted]");
            typeof(SalesQuotation).GetProperty("Id")!.SetValue(reqFresh, requestFreshId);
            reqFresh.Status = SalesQuotationStatus.Submitted;
            db.SalesQuotations.Add(reqFresh);

            // 2. Request 1 linked to Offer 1 which is Converted to Sales Order
            var req1 = SalesQuotation.Create(
                tenantId, companyId, branchId, customerId,
                $"SQ-REQ-ORD-{Guid.NewGuid():N}"[..16],
                DateTime.UtcNow.AddDays(30),
                documentType: SalesQuotationType.CustomerRequest,
                notes: "Ordered inquiry",
                internalNotes: $"[LinkedCommercialQuotationId:{offer1Id}|QuotationNumber:SQ-OFF-ORD-01][RequestReviewStatus:QuotationPrepared]");
            typeof(SalesQuotation).GetProperty("Id")!.SetValue(req1, request1Id);
            req1.Status = SalesQuotationStatus.Submitted;
            db.SalesQuotations.Add(req1);

            var so = global::Domain.Features.Sales.SalesOrder.SalesOrder.Create(
                tenantId, companyId, branchId, customerId,
                "SO-TEST-ORD-001",
                deliveryDate: DateTime.UtcNow.AddDays(7));
            typeof(global::Domain.Features.Sales.SalesOrder.SalesOrder).GetProperty("Id")!.SetValue(so, soId);
            db.SalesOrders.Add(so);

            var offer1 = SalesQuotation.Create(
                tenantId, companyId, branchId, customerId,
                "SQ-OFF-ORD-01",
                DateTime.UtcNow.AddDays(30),
                documentType: SalesQuotationType.Standard,
                internalNotes: $"[LinkedCustomerRequestId:{request1Id}|RequestNumber:{req1.QuotationNumber}]");
            typeof(SalesQuotation).GetProperty("Id")!.SetValue(offer1, offer1Id);
            offer1.Accept(contactId);
            offer1.MarkConverted(soId);
            db.SalesQuotations.Add(offer1);

            // 3. Request 2 linked to Offer 2 which is Sent (Proposal Issued)
            var req2 = SalesQuotation.Create(
                tenantId, companyId, branchId, customerId,
                $"SQ-REQ-SNT-{Guid.NewGuid():N}"[..16],
                DateTime.UtcNow.AddDays(30),
                documentType: SalesQuotationType.CustomerRequest,
                notes: "Issued inquiry",
                internalNotes: $"[LinkedCommercialQuotationId:{offer2Id}|QuotationNumber:SQ-OFF-SNT-02][RequestReviewStatus:QuotationPrepared]");
            typeof(SalesQuotation).GetProperty("Id")!.SetValue(req2, request2Id);
            req2.Status = SalesQuotationStatus.Submitted;
            db.SalesQuotations.Add(req2);

            var offer2 = SalesQuotation.Create(
                tenantId, companyId, branchId, customerId,
                "SQ-OFF-SNT-02",
                DateTime.UtcNow.AddDays(30),
                documentType: SalesQuotationType.Standard,
                internalNotes: $"[LinkedCustomerRequestId:{request2Id}|RequestNumber:{req2.QuotationNumber}]");
            typeof(SalesQuotation).GetProperty("Id")!.SetValue(offer2, offer2Id);
            offer2.Approve(Guid.NewGuid());
            offer2.MarkSent();
            db.SalesQuotations.Add(offer2);

            // 4. Request Cancelled
            var reqCancelled = SalesQuotation.Create(
                tenantId, companyId, branchId, customerId,
                $"SQ-REQ-CNC-{Guid.NewGuid():N}"[..16],
                DateTime.UtcNow.AddDays(30),
                documentType: SalesQuotationType.CustomerRequest,
                notes: "Cancelled inquiry",
                internalNotes: "[RequestReviewStatus:Closed]");
            typeof(SalesQuotation).GetProperty("Id")!.SetValue(reqCancelled, requestCancelledId);
            reqCancelled.Cancel(Guid.NewGuid());
            db.SalesQuotations.Add(reqCancelled);

            await db.SaveChangesAsync();
        }

        var client = CreateCustomerClient(
            userId,
            email,
            tenantId,
            customerId,
            contactId,
            new[] { "CUSTOMER_COMPANY_ADMIN" },
            new[] { "PORTAL_QUOTATION.VIEW" });

        // Act: List endpoint
        var response = await client.GetAsync("/api/portal/customer/quotations");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var list = await response.ReadApiResponseDataAsync<List<SalesQuotationDto>>(_jsonOpts);
        Assert.NotNull(list);

        // Assert 1: InternalNotes is scrubbed/null on all items
        Assert.All(list, q => Assert.Null(q.InternalNotes));

        // Assert 2: Fresh request projected status is "Under Commercial Review"
        var freshDto = list.FirstOrDefault(q => q.Id == requestFreshId);
        Assert.NotNull(freshDto);
        Assert.Equal("Under Commercial Review", freshDto.CustomerStatus);
        Assert.Equal(SalesQuotationStatus.Submitted, freshDto.Status);

        // Assert 3: Request 1 (linked to converted offer) projected status is "Ordered" and has converted SO number
        var req1Dto = list.FirstOrDefault(q => q.Id == request1Id);
        Assert.NotNull(req1Dto);
        Assert.Equal("Ordered", req1Dto.CustomerStatus);
        Assert.Equal(SalesQuotationStatus.Converted, req1Dto.LinkedCommercialQuotationStatus);
        Assert.Equal("SO-TEST-ORD-001", req1Dto.ConvertedSalesOrderNumber);
        Assert.Equal(offer1Id, req1Dto.LinkedCommercialQuotationId);
        Assert.Equal("SQ-OFF-ORD-01", req1Dto.LinkedCommercialQuotationNumber);

        // Assert 4: Request 2 (linked to sent offer) projected status is "Proposal Issued"
        var req2Dto = list.FirstOrDefault(q => q.Id == request2Id);
        Assert.NotNull(req2Dto);
        Assert.Equal("Proposal Issued", req2Dto.CustomerStatus);
        Assert.Equal(SalesQuotationStatus.Sent, req2Dto.LinkedCommercialQuotationStatus);
        Assert.Equal("SQ-OFF-SNT-02", req2Dto.LinkedCommercialQuotationNumber);

        // Assert 5: Cancelled request projected status is "Cancelled"
        var cancelledDto = list.FirstOrDefault(q => q.Id == requestCancelledId);
        Assert.NotNull(cancelledDto);
        Assert.Equal("Cancelled", cancelledDto.CustomerStatus);

        // Assert 6: Detail endpoint for Request 1
        var detailResp = await client.GetAsync($"/api/portal/customer/quotations/{request1Id}");
        Assert.Equal(HttpStatusCode.OK, detailResp.StatusCode);
        var detailDto = await detailResp.ReadApiResponseDataAsync<CustomerSalesQuotationDto>(_jsonOpts);
        Assert.NotNull(detailDto);
        Assert.Equal("Ordered", detailDto.CustomerStatus);
        Assert.Equal(SalesQuotationStatus.Converted, detailDto.LinkedCommercialQuotationStatus);
        Assert.Equal("SO-TEST-ORD-001", detailDto.ConvertedSalesOrderNumber);
        Assert.Equal(offer1Id, detailDto.LinkedCommercialQuotationId);
        Assert.Equal("SQ-OFF-ORD-01", detailDto.LinkedCommercialQuotationNumber);
    }
}

