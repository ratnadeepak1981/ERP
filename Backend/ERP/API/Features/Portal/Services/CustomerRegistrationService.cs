using System;
using System.Threading;
using System.Threading.Tasks;
using API.Features.Portal.DTOs;
using Domain.Features.MasterData.Address;
using Domain.Features.MasterData.AddressType;
using Domain.Features.MasterData.Contact;
using Domain.Infrastructure.Persistence;
using ERP.Domain.Features.CRM.Deduplication;
using ERP.Domain.Features.MasterData.Customer;
using Microsoft.EntityFrameworkCore;
using Security.Bootstrap.Roles;
using Security.Core.Models;
using Security.Infrastructure.Persistence;
using Security.Services;

namespace API.Features.Portal.Services;

/// <summary>
/// Implements Company Customer registration and identity foundation in accordance with Phase 1.
/// Reuses existing Customer Master, Contact, Deduplication, Security User, and PasswordService.
/// </summary>
public class CustomerRegistrationService : ICustomerRegistrationService
{
    private readonly DomainDbContext _domainContext;
    private readonly SecurityDbContext _securityContext;
    private readonly ICustomerDeduplicationService _deduplicationService;
    private readonly PasswordService _passwordService;

    public CustomerRegistrationService(
        DomainDbContext domainContext,
        SecurityDbContext securityContext,
        ICustomerDeduplicationService deduplicationService,
        PasswordService passwordService)
    {
        _domainContext = domainContext ?? throw new ArgumentNullException(nameof(domainContext));
        _securityContext = securityContext ?? throw new ArgumentNullException(nameof(securityContext));
        _deduplicationService = deduplicationService ?? throw new ArgumentNullException(nameof(deduplicationService));
        _passwordService = passwordService ?? throw new ArgumentNullException(nameof(passwordService));
    }

    public async Task<CustomerRegistrationResult> RegisterCompanyCustomerAsync(
        RegisterCompanyCustomerRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw new ArgumentNullException(nameof(request));

        // 1. Mandatory Input Validation
        if (request.TenantId == Guid.Empty)
            throw new ArgumentException("Tenant ID is required.", nameof(request.TenantId));

        if (string.IsNullOrWhiteSpace(request.CompanyName))
            throw new ArgumentException("Company name is required.", nameof(request.CompanyName));

        if (string.IsNullOrWhiteSpace(request.ContactPersonName))
            throw new ArgumentException("Contact person full name is required.", nameof(request.ContactPersonName));

        if (string.IsNullOrWhiteSpace(request.Email) || !request.Email.Contains('@'))
            throw new ArgumentException("A valid personal business email address is required.", nameof(request.Email));

        if (string.IsNullOrWhiteSpace(request.Password))
            throw new ArgumentException("Password is required.", nameof(request.Password));

        if (request.Password != request.ConfirmPassword)
            throw new ArgumentException("Password and confirmation password do not match.", nameof(request.ConfirmPassword));

        if (!string.IsNullOrWhiteSpace(request.PostalCode) && request.PostalCode.Trim().Length > 20)
            throw new ArgumentException("Postal code cannot exceed 20 characters.", nameof(request.PostalCode));

        var normalizedEmail = request.Email.Trim().ToLowerInvariant();

        // 2. Security User Uniqueness Validation
        var existingUser = await _securityContext.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.TenantId == request.TenantId &&
                                      (u.Email == normalizedEmail || u.Username == normalizedEmail),
                                 cancellationToken);

        if (existingUser != null)
        {
            throw new InvalidOperationException("A user with this email address is already registered in this tenant.");
        }

        // 3. Customer Company Deduplication Check
        var matchCriteria = new CustomerMatchCriteria
        {
            CustomerName = request.CompanyName.Trim(),
            TaxNumber = request.TaxNumber?.Trim(),
            Email = request.CompanyEmail?.Trim(),
            Phone = request.CompanyPhone?.Trim()
        };

        var duplicateResult = await _deduplicationService.FindDuplicateAsync(request.TenantId, matchCriteria, cancellationToken);
        bool isExistingMatched = false;
        Customer customer;

        if (duplicateResult.MatchedCustomerId.HasValue)
        {
            var matched = await _domainContext.Customers
                .FirstOrDefaultAsync(c => c.TenantId == request.TenantId && c.CustomerId == duplicateResult.MatchedCustomerId.Value, cancellationToken);

            if (matched != null)
            {
                isExistingMatched = true;
                customer = matched;
            }
            else
            {
                customer = CreateNewCustomer(request, normalizedEmail);
                _domainContext.Customers.Add(customer);
            }
        }
        else
        {
            customer = CreateNewCustomer(request, normalizedEmail);
            _domainContext.Customers.Add(customer);
        }

        // 3b. Auto-Link Initial Address to Address Master if provided during self-registration
        if (!isExistingMatched && !string.IsNullOrWhiteSpace(request.AddressLine1))
        {
            var addressType = await _domainContext.AddressTypes
                .FirstOrDefaultAsync(at => (at.TenantId == request.TenantId || at.TenantId == null) && (at.Code == "HEAD_OFFICE" || at.Code == "PRIMARY"), cancellationToken);

            if (addressType == null)
            {
                addressType = AddressType.Create(request.TenantId, "HEAD_OFFICE", "Head Office");
                _domainContext.AddressTypes.Add(addressType);
            }

            var companyPrefix = string.IsNullOrWhiteSpace(request.CompanyName) ? "Corporate Office" : request.CompanyName.Trim();
            if (companyPrefix.Length > 85)
            {
                companyPrefix = companyPrefix[..85];
            }

            var address = Address.Create(
                request.TenantId,
                $"{companyPrefix} - Head Office",
                request.AddressLine1.Trim(),
                string.IsNullOrWhiteSpace(request.City) ? "Default" : request.City.Trim(),
                request.AddressLine2?.Trim(),
                stateProvince: null,
                postalCode: request.PostalCode?.Trim(),
                countryId: null,
                unmatchedCountryText: request.Country?.Trim());

            _domainContext.Addresses.Add(address);

            var customerAddress = CustomerAddress.Create(
                request.TenantId,
                customer.CustomerId,
                address.AddressId,
                addressType.AddressTypeId,
                isDefault: true);

            _domainContext.CustomerAddresses.Add(customerAddress);
        }

        // 4. Resolve or Initialize ContactType
        var contactType = await _domainContext.ContactTypes
            .FirstOrDefaultAsync(ct => (ct.TenantId == request.TenantId || ct.TenantId == null) && ct.Code == "PRIMARY", cancellationToken)
            ?? await _domainContext.ContactTypes.FirstOrDefaultAsync(ct => ct.TenantId == request.TenantId || ct.TenantId == null, cancellationToken);

        if (contactType == null)
        {
            contactType = ContactType.Create(request.TenantId, "PRIMARY", "Primary Contact");
            _domainContext.ContactTypes.Add(contactType);
        }

        // 5. Create Human Contact & CustomerContact Association
        var userId = Guid.NewGuid();
        var contact = Contact.Create(
            request.TenantId,
            request.ContactPersonName.Trim(),
            request.JobTitle?.Trim(),
            normalizedEmail,
            request.MobileNumber?.Trim(),
            request.MobileNumber?.Trim(),
            contactId: userId);

        _domainContext.Contacts.Add(contact);

        var hasExistingPrimary = isExistingMatched && await _domainContext.CustomerContacts
            .AnyAsync(cc => cc.TenantId == request.TenantId && cc.CustomerId == customer.CustomerId && cc.IsPrimary && cc.IsActive, cancellationToken);

        var customerContact = CustomerContact.Create(
            request.TenantId,
            customer.CustomerId,
            contact.ContactId,
            contactType.ContactTypeId,
            isPrimary: !hasExistingPrimary);

        _domainContext.CustomerContacts.Add(customerContact);

        await _domainContext.SaveChangesAsync(cancellationToken);

        // 6. Create Security User & Assign Customer Role (Distinct from Employee)
        var user = new User
        {
            Id = userId,
            TenantId = request.TenantId,
            Username = normalizedEmail,
            Email = normalizedEmail,
            PasswordHash = _passwordService.HashPassword(request.Password),
            IsActive = true // Immediate login allowed in Phase 1 (Email verification deferred)
        };

        _securityContext.Users.Add(user);

        var customerRole = await _securityContext.Roles
            .FirstOrDefaultAsync(r => r.TenantId == request.TenantId && (r.TemplateKey == "CUSTOMER_COMPANY_ADMIN" || r.Name == "CUSTOMER_COMPANY_ADMIN"), cancellationToken);

        if (customerRole == null)
        {
            var template = StandardRoleTemplates.Find("CUSTOMER_COMPANY_ADMIN");
            customerRole = new Role
            {
                Id = Guid.NewGuid(),
                TenantId = request.TenantId,
                Name = template?.Name ?? "CUSTOMER_COMPANY_ADMIN",
                Description = template?.Description ?? "Customer Company Administrator (Portal)",
                IsSystemRole = false,
                IsActive = true,
                TemplateKey = "CUSTOMER_COMPANY_ADMIN",
                TemplateVersion = template?.Version ?? StandardRoleTemplates.CurrentVersion
            };
            _securityContext.Roles.Add(customerRole);

            if (template != null)
            {
                var permissions = await _securityContext.Permissions
                    .Where(p => template.PermissionCodes.Contains(p.Code))
                    .ToListAsync(cancellationToken);

                foreach (var perm in permissions)
                {
                    _securityContext.RolePermissions.Add(new RolePermission
                    {
                        Id = Guid.NewGuid(),
                        RoleId = customerRole.Id,
                        PermissionId = perm.Id
                    });
                }
            }
        }

        var userRole = new UserRole
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            RoleId = customerRole.Id
        };
        _securityContext.UserRoles.Add(userRole);

        await _securityContext.SaveChangesAsync(cancellationToken);

        // 7. Formulate Registration Response
        return new CustomerRegistrationResult
        {
            CustomerId = customer.CustomerId,
            CustomerCode = customer.CustomerCode,
            CompanyName = customer.CustomerName,
            ContactId = contact.ContactId,
            UserId = user.Id,
            Email = user.Email,
            IsExistingCompanyMatched = isExistingMatched,
            RequiresAuthorization = hasExistingPrimary,
            CanLoginImmediately = true,
            Message = hasExistingPrimary
                ? "Account registered and linked to existing company profile. Secondary company representation authority requires authorization."
                : "Company customer account registered successfully. You may log in immediately."
        };
    }

    public async Task<CustomerRegistrationResult> RegisterIndividualCustomerAsync(
        RegisterIndividualCustomerRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
            throw new ArgumentNullException(nameof(request));

        if (request.TenantId == Guid.Empty)
            throw new ArgumentException("Tenant ID is required.", nameof(request.TenantId));

        if (string.IsNullOrWhiteSpace(request.FirstName))
            throw new ArgumentException("First name is required.", nameof(request.FirstName));

        if (string.IsNullOrWhiteSpace(request.LastName))
            throw new ArgumentException("Last name is required.", nameof(request.LastName));

        if (string.IsNullOrWhiteSpace(request.Email) || !request.Email.Contains('@'))
            throw new ArgumentException("A valid personal email address is required.", nameof(request.Email));

        if (string.IsNullOrWhiteSpace(request.Password))
            throw new ArgumentException("Password is required.", nameof(request.Password));

        if (request.Password != request.ConfirmPassword)
            throw new ArgumentException("Password and confirmation password do not match.", nameof(request.ConfirmPassword));

        if (!string.IsNullOrWhiteSpace(request.PostalCode) && request.PostalCode.Trim().Length > 20)
            throw new ArgumentException("Postal code cannot exceed 20 characters.", nameof(request.PostalCode));

        var normalizedEmail = request.Email.Trim().ToLowerInvariant();

        // 1. Validate User Uniqueness
        var existingUser = await _securityContext.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.TenantId == request.TenantId &&
                                      (u.Email == normalizedEmail || u.Username == normalizedEmail),
                                 cancellationToken);

        if (existingUser != null)
        {
            throw new InvalidOperationException("A user with this email address is already registered in this tenant.");
        }

        // 2. Create Individual Customer Master Record (Zero Price Card Overhead)
        var fullName = $"{request.FirstName.Trim()} {request.LastName.Trim()}";
        var customerCode = $"CUST-IND-{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        var customer = Customer.Create(
            request.TenantId,
            customerCode,
            fullName,
            contactPerson: fullName,
            email: normalizedEmail,
            phone: request.MobileNumber?.Trim(),
            addressLine1: request.AddressLine1?.Trim(),
            addressLine2: request.AddressLine2?.Trim(),
            city: string.IsNullOrWhiteSpace(request.City) ? string.Empty : request.City.Trim(),
            postalCode: request.PostalCode?.Trim(),
            country: request.Country?.Trim(),
            taxNumber: null,
            creditLimit: 0m,
            paymentTerms: null,
            defaultSalesPriceCardId: null);

        _domainContext.Customers.Add(customer);

        // 2b. Auto-Link Initial Address to Address Master if provided during self-registration
        if (!string.IsNullOrWhiteSpace(request.AddressLine1))
        {
            var addressType = await _domainContext.AddressTypes
                .FirstOrDefaultAsync(at => (at.TenantId == request.TenantId || at.TenantId == null) && (at.Code == "HOME" || at.Code == "DELIVERY" || at.Code == "PRIMARY"), cancellationToken);

            if (addressType == null)
            {
                addressType = AddressType.Create(request.TenantId, "DELIVERY", "Delivery Address");
                _domainContext.AddressTypes.Add(addressType);
            }

            var namePrefix = string.IsNullOrWhiteSpace(fullName) ? "Personal Address" : fullName;
            if (namePrefix.Length > 85)
            {
                namePrefix = namePrefix[..85];
            }

            var address = Address.Create(
                request.TenantId,
                $"{namePrefix} - Home",
                request.AddressLine1.Trim(),
                string.IsNullOrWhiteSpace(request.City) ? "Default" : request.City.Trim(),
                request.AddressLine2?.Trim(),
                stateProvince: null,
                postalCode: request.PostalCode?.Trim(),
                countryId: null,
                unmatchedCountryText: request.Country?.Trim());

            _domainContext.Addresses.Add(address);

            var customerAddress = CustomerAddress.Create(
                request.TenantId,
                customer.CustomerId,
                address.AddressId,
                addressType.AddressTypeId,
                isDefault: true);

            _domainContext.CustomerAddresses.Add(customerAddress);
        }

        // 3. Resolve or create primary ContactType
        var contactType = await _domainContext.ContactTypes
            .FirstOrDefaultAsync(ct => (ct.TenantId == request.TenantId || ct.TenantId == null) && ct.Code == "PRIMARY", cancellationToken)
            ?? await _domainContext.ContactTypes.FirstOrDefaultAsync(ct => ct.TenantId == request.TenantId || ct.TenantId == null, cancellationToken);

        if (contactType == null)
        {
            contactType = ContactType.Create(request.TenantId, "PRIMARY", "Primary Contact");
            _domainContext.ContactTypes.Add(contactType);
        }

        // 4. Create Personal Contact & CustomerContact Association
        var userId = Guid.NewGuid();
        var contact = Contact.Create(
            request.TenantId,
            fullName,
            jobTitle: "Individual Customer",
            email: normalizedEmail,
            phone: request.MobileNumber?.Trim(),
            mobileNumber: request.MobileNumber?.Trim(),
            contactId: userId);

        _domainContext.Contacts.Add(contact);

        var customerContact = CustomerContact.Create(
            request.TenantId,
            customer.CustomerId,
            contact.ContactId,
            contactType.ContactTypeId,
            isPrimary: true);

        _domainContext.CustomerContacts.Add(customerContact);

        await _domainContext.SaveChangesAsync(cancellationToken);

        // 5. Create Security User & Assign CUSTOMER_INDIVIDUAL Role
        var user = new User
        {
            Id = userId,
            TenantId = request.TenantId,
            Username = normalizedEmail,
            Email = normalizedEmail,
            PasswordHash = _passwordService.HashPassword(request.Password),
            IsActive = true
        };

        _securityContext.Users.Add(user);

        var customerRole = await _securityContext.Roles
            .FirstOrDefaultAsync(r => r.TenantId == request.TenantId && (r.TemplateKey == "CUSTOMER_INDIVIDUAL" || r.Name == "CUSTOMER_INDIVIDUAL"), cancellationToken);

        if (customerRole == null)
        {
            var template = StandardRoleTemplates.Find("CUSTOMER_INDIVIDUAL");
            customerRole = new Role
            {
                Id = Guid.NewGuid(),
                TenantId = request.TenantId,
                Name = template?.Name ?? "CUSTOMER_INDIVIDUAL",
                Description = template?.Description ?? "Individual Retail Customer (Portal)",
                IsSystemRole = false,
                IsActive = true,
                TemplateKey = "CUSTOMER_INDIVIDUAL",
                TemplateVersion = template?.Version ?? StandardRoleTemplates.CurrentVersion
            };
            _securityContext.Roles.Add(customerRole);

            if (template != null)
            {
                var permissions = await _securityContext.Permissions
                    .Where(p => template.PermissionCodes.Contains(p.Code))
                    .ToListAsync(cancellationToken);

                foreach (var perm in permissions)
                {
                    _securityContext.RolePermissions.Add(new RolePermission
                    {
                        Id = Guid.NewGuid(),
                        RoleId = customerRole.Id,
                        PermissionId = perm.Id
                    });
                }
            }
        }

        var userRole = new UserRole
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            RoleId = customerRole.Id
        };
        _securityContext.UserRoles.Add(userRole);

        await _securityContext.SaveChangesAsync(cancellationToken);

        return new CustomerRegistrationResult
        {
            CustomerId = customer.CustomerId,
            CustomerCode = customer.CustomerCode,
            CompanyName = customer.CustomerName,
            ContactId = contact.ContactId,
            UserId = user.Id,
            Email = user.Email,
            IsExistingCompanyMatched = false,
            RequiresAuthorization = false,
            CanLoginImmediately = true,
            Message = "Individual customer account registered successfully. You may log in immediately."
        };
    }

    private static Customer CreateNewCustomer(RegisterCompanyCustomerRequest request, string normalizedEmail)
    {
        var customerCode = $"CUST-{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        return Customer.Create(
            request.TenantId,
            customerCode,
            request.CompanyName.Trim(),
            contactPerson: request.ContactPersonName.Trim(),
            email: string.IsNullOrWhiteSpace(request.CompanyEmail) ? normalizedEmail : request.CompanyEmail.Trim(),
            phone: string.IsNullOrWhiteSpace(request.CompanyPhone) ? request.MobileNumber?.Trim() : request.CompanyPhone.Trim(),
            addressLine1: request.AddressLine1?.Trim(),
            addressLine2: request.AddressLine2?.Trim(),
            city: string.IsNullOrWhiteSpace(request.City) ? string.Empty : request.City.Trim(),
            postalCode: request.PostalCode?.Trim(),
            country: request.Country?.Trim(),
            taxNumber: request.TaxNumber?.Trim(),
            creditLimit: 0m,
            paymentTerms: null);
    }
}
