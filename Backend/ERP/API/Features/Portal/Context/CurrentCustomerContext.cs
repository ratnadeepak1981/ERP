using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using Domain.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;

namespace API.Features.Portal.Context;

/// <summary>
/// Encapsulates the resolved customer identity context from the authenticated Customer JWT.
/// Recognizes both dedicated Customer tokens (portal_type == "CUSTOMER") and unified login tokens
/// holding customer roles, resolving underlying Customer and Contact records transparently.
/// </summary>
public interface ICurrentCustomerContext
{
    Guid UserId { get; }
    Guid TenantId { get; }
    Guid CustomerId { get; }
    Guid ContactId { get; }
    string PortalType { get; }
    bool IsCustomer { get; }
    IReadOnlyCollection<string> Roles { get; }
    IReadOnlyCollection<string> Permissions { get; }
}

public class CurrentCustomerContext : ICurrentCustomerContext
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly DomainDbContext _domainContext;

    public CurrentCustomerContext(
        IHttpContextAccessor httpContextAccessor,
        DomainDbContext domainContext)
    {
        _httpContextAccessor = httpContextAccessor ?? throw new ArgumentNullException(nameof(httpContextAccessor));
        _domainContext = domainContext ?? throw new ArgumentNullException(nameof(domainContext));
    }

    private ClaimsPrincipal? User => _httpContextAccessor.HttpContext?.User;

    public Guid UserId
    {
        get
        {
            var value = User?.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? User?.FindFirstValue(JwtRegisteredClaimNames.Sub);

            return Guid.TryParse(value, out var id) ? id : Guid.Empty;
        }
    }

    public Guid TenantId
    {
        get
        {
            var value = User?.FindFirstValue("tenant_id");
            return Guid.TryParse(value, out var id) ? id : Guid.Empty;
        }
    }

    public Guid CustomerId
    {
        get
        {
            var value = User?.FindFirstValue("customer_id");
            if (Guid.TryParse(value, out var id) && id != Guid.Empty)
            {
                return id;
            }

            // Fallback resolution for unified login sessions
            if (UserId != Guid.Empty && TenantId != Guid.Empty)
            {
                // 1. Direct match by ContactId == UserId
                var customerId = _domainContext.CustomerContacts
                    .Where(cc => cc.TenantId == TenantId && cc.ContactId == UserId && cc.IsActive)
                    .Select(cc => cc.CustomerId)
                    .FirstOrDefault();

                if (customerId != Guid.Empty)
                {
                    return customerId;
                }

                // 2. Match human contact by email or username
                var identityName = User?.FindFirstValue(ClaimTypes.Email)
                    ?? User?.FindFirstValue(ClaimTypes.Name)
                    ?? User?.Identity?.Name;

                if (!string.IsNullOrWhiteSpace(identityName))
                {
                    var normalizedEmail = identityName.Trim().ToLowerInvariant();
                    var contact = _domainContext.Contacts
                        .FirstOrDefault(c => c.TenantId == TenantId && c.IsActive &&
                                             (c.ContactId == UserId || (c.Email != null && c.Email.ToLower() == normalizedEmail)));

                    if (contact != null)
                    {
                        var custIdFromContact = _domainContext.CustomerContacts
                            .Where(cc => cc.TenantId == TenantId && cc.ContactId == contact.ContactId && cc.IsActive)
                            .Select(cc => cc.CustomerId)
                            .FirstOrDefault();

                        if (custIdFromContact != Guid.Empty)
                        {
                            return custIdFromContact;
                        }
                    }

                    // 3. Match customer company directly by email
                    var directCustomer = _domainContext.Customers
                        .FirstOrDefault(c => c.TenantId == TenantId && c.IsActive && c.Email != null && c.Email.ToLower() == normalizedEmail);

                    if (directCustomer != null)
                    {
                        return directCustomer.CustomerId;
                    }
                }
            }

            return Guid.Empty;
        }
    }

    public Guid ContactId
    {
        get
        {
            var value = User?.FindFirstValue("contact_id");
            if (Guid.TryParse(value, out var id) && id != Guid.Empty)
            {
                return id;
            }

            if (UserId != Guid.Empty && TenantId != Guid.Empty)
            {
                var directContact = _domainContext.Contacts
                    .FirstOrDefault(c => c.TenantId == TenantId && c.ContactId == UserId && c.IsActive);
                if (directContact != null)
                {
                    return directContact.ContactId;
                }

                var identityName = User?.FindFirstValue(ClaimTypes.Email)
                    ?? User?.FindFirstValue(ClaimTypes.Name)
                    ?? User?.Identity?.Name;

                if (!string.IsNullOrWhiteSpace(identityName))
                {
                    var normalizedEmail = identityName.Trim().ToLowerInvariant();
                    var contact = _domainContext.Contacts
                        .FirstOrDefault(c => c.TenantId == TenantId && c.IsActive && c.Email != null && c.Email.ToLower() == normalizedEmail);
                    if (contact != null)
                    {
                        return contact.ContactId;
                    }
                }
            }

            return UserId;
        }
    }

    public string PortalType
    {
        get
        {
            var portalType = User?.FindFirstValue("portal_type");
            if (!string.IsNullOrWhiteSpace(portalType))
            {
                return portalType;
            }

            if (Roles.Any(r => r.Contains("CUSTOMER", StringComparison.OrdinalIgnoreCase) || r.Contains("Customer", StringComparison.OrdinalIgnoreCase)))
            {
                return "CUSTOMER";
            }

            return string.Empty;
        }
    }

    public bool IsCustomer =>
        (string.Equals(PortalType, "CUSTOMER", StringComparison.OrdinalIgnoreCase) ||
         Roles.Any(r => r.Contains("CUSTOMER", StringComparison.OrdinalIgnoreCase) || r.Contains("Customer", StringComparison.OrdinalIgnoreCase))) &&
        CustomerId != Guid.Empty &&
        TenantId != Guid.Empty &&
        UserId != Guid.Empty;

    public IReadOnlyCollection<string> Roles =>
        User?.FindAll(c => c.Type == ClaimTypes.Role || c.Type == "role" || c.Type == "roles")
            .Select(c => c.Value).ToList() ?? [];

    public IReadOnlyCollection<string> Permissions
    {
        get
        {
            if (User == null) return [];
            var raw = User.FindAll("permission").Select(c => c.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var normalized = new HashSet<string>(raw, StringComparer.OrdinalIgnoreCase);

            foreach (var perm in raw)
            {
                if (perm.StartsWith("PORTAL.", StringComparison.OrdinalIgnoreCase))
                {
                    normalized.Add("PORTAL_" + perm[7..]);
                }
                else if (perm.StartsWith("PORTAL_", StringComparison.OrdinalIgnoreCase))
                {
                    normalized.Add("PORTAL." + perm[7..]);
                }
            }

            return normalized;
        }
    }
}
