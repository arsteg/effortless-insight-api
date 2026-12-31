using EffortlessInsight.Api.Data;
using EffortlessInsight.Api.Data.Entities.Billing;
using EffortlessInsight.Api.DTOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using System.Text.Json;

namespace EffortlessInsight.Api.Services.Billing;

/// <summary>
/// Implementation of the plan service.
/// </summary>
public class PlanService : IPlanService
{
    private readonly ApplicationDbContext _dbContext;
    private readonly IDistributedCache _cache;
    private readonly ILogger<PlanService> _logger;

    private const string PlansCacheKey = "billing:plans:all";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(1);
    private const decimal GstRate = 18.00m;

    public PlanService(
        ApplicationDbContext dbContext,
        IDistributedCache cache,
        ILogger<PlanService> logger)
    {
        _dbContext = dbContext;
        _cache = cache;
        _logger = logger;
    }

    public async Task<PlansListResponse> GetAllPlansAsync()
    {
        var plans = await GetActivePublicPlansAsync();

        var planDtos = plans.Select(MapToPlanDto).ToList();

        // Add-ons (could be stored in DB, but for now hardcoded as per spec)
        var addOns = new List<AddOnDto>
        {
            new("extra_notices_50", "Extra 50 Notices", "Additional notice quota", 49900, "monthly"),
            new("extra_user_seat", "Extra User Seat", "One additional user", 49900, "monthly"),
            new("extra_storage_20gb", "Extra 20GB Storage", "Additional storage", 19900, "monthly"),
            new("priority_processing", "Priority Processing", "Faster AI analysis", 99900, "monthly"),
            new("api_rate_increase", "API Rate Limit Increase", "10x API rate limit", 199900, "monthly")
        };

        return new PlansListResponse(planDtos, addOns);
    }

    public async Task<SubscriptionPlan?> GetPlanByCodeAsync(string code)
    {
        var plans = await GetActivePlansAsync();
        return plans.FirstOrDefault(p => p.Code == code);
    }

    public async Task<SubscriptionPlan?> GetPlanByIdAsync(Guid id)
    {
        return await _dbContext.SubscriptionPlans
            .FirstOrDefaultAsync(p => p.Id == id && p.IsActive);
    }

    public async Task<PlanLimits?> GetPlanLimitsAsync(string planCode)
    {
        var plan = await GetPlanByCodeAsync(planCode);
        return plan?.Limits;
    }

    public async Task<SubscriptionPlan?> GetDefaultPlanAsync()
    {
        return await GetPlanByCodeAsync("free");
    }

    public SubscriptionPricingDto CalculateSubscriptionPrice(
        SubscriptionPlan plan,
        string billingCycle,
        int additionalSeats,
        int? discountAmount = null)
    {
        var baseAmount = GetPriceForCycle(plan, billingCycle) ?? 0;
        var perSeatPrice = GetPerSeatPriceForCycle(plan, billingCycle) ?? 0;

        var additionalSeatsAmount = additionalSeats * perSeatPrice;
        var subtotal = baseAmount + additionalSeatsAmount - (discountAmount ?? 0);

        if (subtotal < 0) subtotal = 0;

        var gstAmount = (int)Math.Round(subtotal * GstRate / 100);
        var total = subtotal + gstAmount;

        return new SubscriptionPricingDto(
            BaseAmount: baseAmount,
            AdditionalSeatsAmount: additionalSeatsAmount,
            Subtotal: subtotal,
            GstRate: GstRate,
            GstAmount: gstAmount,
            Total: total,
            Currency: plan.Currency
        );
    }

    public int CalculateProration(
        SubscriptionPlan currentPlan,
        SubscriptionPlan newPlan,
        string currentCycle,
        string newCycle,
        int currentSeats,
        int newSeats,
        DateTime periodStart,
        DateTime periodEnd)
    {
        // Free plan upgrades: no proration credit, charge full new plan price
        // for the new billing cycle starting from today.
        // Free plans have a 100-year period which would produce incorrect proration.
        var currentMonthlyPrice = currentPlan.PricingMonthly ?? 0;
        var currentAnnualPrice = currentPlan.PricingAnnually ?? 0;
        var isCurrentPlanFree = currentMonthlyPrice == 0 && currentAnnualPrice == 0;

        if (isCurrentPlanFree)
        {
            // Return full new plan price with GST for free→paid upgrades
            var fullPlanPricing = CalculateSubscriptionPrice(newPlan, newCycle, newSeats);
            return fullPlanPricing.Total;
        }

        var totalDays = (periodEnd - periodStart).TotalDays;
        var remainingDays = (periodEnd - DateTime.UtcNow).TotalDays;

        if (remainingDays <= 0 || totalDays <= 0)
            return 0;

        var remainingFraction = remainingDays / totalDays;

        // Calculate current plan value for remaining period
        var currentPricing = CalculateSubscriptionPrice(currentPlan, currentCycle, currentSeats);
        var currentRemainingValue = (int)(currentPricing.Subtotal * remainingFraction);

        // Calculate new plan value for remaining period
        var newPricing = CalculateSubscriptionPrice(newPlan, newCycle, newSeats);
        var newRemainingValue = (int)(newPricing.Subtotal * remainingFraction);

        // Proration amount (credit if negative, charge if positive)
        var prorationAmount = newRemainingValue - currentRemainingValue;

        // Add GST to proration
        var prorationWithGst = (int)(prorationAmount * (1 + GstRate / 100));

        return prorationWithGst;
    }

    public string GetPlanChangeType(
        SubscriptionPlan currentPlan,
        SubscriptionPlan newPlan,
        string currentCycle,
        string newCycle)
    {
        var currentPrice = GetPriceForCycle(currentPlan, currentCycle) ?? 0;
        var newPrice = GetPriceForCycle(newPlan, newCycle) ?? 0;

        // Normalize to monthly for comparison
        currentPrice = NormalizeToMonthly(currentPrice, currentCycle);
        newPrice = NormalizeToMonthly(newPrice, newCycle);

        return newPrice > currentPrice ? "upgrade" : "downgrade";
    }

    /// <summary>
    /// Normalizes a price to monthly equivalent for comparison.
    /// </summary>
    private static int NormalizeToMonthly(int price, string billingCycle)
    {
        return billingCycle switch
        {
            BillingCycle.Weekly => price * 4, // Approximate 4 weeks per month
            BillingCycle.Monthly => price,
            BillingCycle.Annually => price / 12,
            _ => price
        };
    }

    /// <summary>
    /// Gets extended plan pricing with annual savings calculation.
    /// Annual pricing applies 10/12 ratio (2 months free) discount.
    /// </summary>
    /// <param name="planCode">The plan code.</param>
    /// <returns>Extended pricing information including annual savings.</returns>
    public async Task<ExtendedPlanPricingDto?> GetPlanPricingAsync(string planCode)
    {
        var plan = await GetPlanByCodeAsync(planCode);
        if (plan == null)
            return null;

        return CalculateExtendedPricing(plan);
    }

    /// <summary>
    /// Calculates extended pricing with annual discount (2 months free = 10/12 ratio).
    /// </summary>
    private static ExtendedPlanPricingDto CalculateExtendedPricing(SubscriptionPlan plan)
    {
        var monthlyPrice = plan.PricingMonthly ?? 0;

        // Annual price should be 10 months worth (2 months free)
        // If stored annual price exists, use it; otherwise calculate
        var annualPrice = plan.PricingAnnually ?? (monthlyPrice * 10);

        // Calculate savings and discount percentage
        var fullYearPrice = monthlyPrice * 12;
        var annualSavings = fullYearPrice > 0 ? fullYearPrice - annualPrice : 0;
        var effectiveMonthlyRate = annualPrice > 0 ? annualPrice / 12 : 0;

        // Calculate discount percentage (should be ~16.67% for 2 months free)
        var annualDiscount = fullYearPrice > 0
            ? (int)Math.Round((1.0 - (double)annualPrice / fullYearPrice) * 100)
            : (int?)null;

        return new ExtendedPlanPricingDto(
            Monthly: plan.PricingMonthly,
            Annually: annualPrice > 0 ? annualPrice : null,
            Currency: plan.Currency,
            AnnualDiscount: annualDiscount,
            AnnualSavings: annualSavings > 0 ? annualSavings : null,
            EffectiveMonthlyRate: effectiveMonthlyRate > 0 ? effectiveMonthlyRate : null,
            PerSeat: plan.PerSeatWeekly.HasValue || plan.PerSeatMonthly.HasValue || plan.PerSeatAnnually.HasValue
                ? new PerSeatPricingDto(
                    plan.PerSeatWeekly,
                    plan.PerSeatMonthly,
                    plan.PerSeatAnnually ?? (plan.PerSeatMonthly.HasValue ? plan.PerSeatMonthly.Value * 10 : null))
                : null
        );
    }

    /// <summary>
    /// Calculates the annual price using the 10/12 discount (2 months free).
    /// </summary>
    /// <param name="monthlyPrice">The monthly price in paise.</param>
    /// <returns>The annual price with 2 months free discount.</returns>
    public static int CalculateAnnualPriceWithDiscount(int monthlyPrice)
    {
        // 2 months free = pay for 10 months
        return monthlyPrice * 10;
    }

    private async Task<List<SubscriptionPlan>> GetActivePlansAsync()
    {
        // Try cache first (gracefully handle Redis unavailability)
        try
        {
            var cached = await _cache.GetStringAsync(PlansCacheKey);
            if (!string.IsNullOrEmpty(cached))
            {
                try
                {
                    var cachedPlans = JsonSerializer.Deserialize<List<SubscriptionPlan>>(cached);
                    if (cachedPlans != null)
                        return cachedPlans;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to deserialize cached plans");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read plans from cache, falling back to database");
        }

        // Fetch from database
        var plans = await _dbContext.SubscriptionPlans
            .Where(p => p.IsActive)
            .OrderBy(p => p.SortOrder)
            .ToListAsync();

        // Cache the results
        try
        {
            var serialized = JsonSerializer.Serialize(plans);
            await _cache.SetStringAsync(PlansCacheKey, serialized, new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = CacheDuration
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to cache plans");
        }

        return plans;
    }

    /// <summary>
    /// Gets all active public plans (excludes internal plans like ca_operator).
    /// Used for public-facing plan listings where internal plans should not be shown.
    /// </summary>
    private async Task<List<SubscriptionPlan>> GetActivePublicPlansAsync()
    {
        var allPlans = await GetActivePlansAsync();
        return allPlans.Where(p => p.IsPublic).ToList();
    }

    private static PlanDto MapToPlanDto(SubscriptionPlan plan)
    {
        var annualDiscount = plan.PricingMonthly.HasValue && plan.PricingAnnually.HasValue
            ? (int)Math.Round((1 - (plan.PricingAnnually.Value / 12.0) / plan.PricingMonthly.Value) * 100)
            : (int?)null;

        // Use null-coalescing to handle potential deserialization issues from cache
        var limits = plan.Limits ?? new PlanLimits();

        return new PlanDto(
            Id: plan.Id,
            Code: plan.Code,
            Name: plan.Name,
            DisplayName: plan.DisplayName,
            Description: plan.Description,
            Pricing: new PlanPricingDto(
                Weekly: plan.PricingWeekly,
                Monthly: plan.PricingMonthly,
                Annually: plan.PricingAnnually,
                Currency: plan.Currency,
                AnnualDiscount: annualDiscount,
                PerSeat: plan.PerSeatWeekly.HasValue || plan.PerSeatMonthly.HasValue || plan.PerSeatAnnually.HasValue
                    ? new PerSeatPricingDto(plan.PerSeatWeekly, plan.PerSeatMonthly, plan.PerSeatAnnually)
                    : null
            ),
            Limits: new PlanLimitsDto(
                NoticesPerMonth: limits.NoticesPerMonth,
                Users: limits.Users,
                StorageGb: limits.StorageGb,
                OrganizationsCount: limits.OrganizationsCount,
                AdditionalUsersAllowed: limits.AdditionalUsersAllowed,
                ApiCalls: limits.ApiCalls,
                GstinsAllowed: limits.GstinsAllowed
            ),
            Features: plan.Features ?? [],
            IsPopular: plan.IsPopular,
            TrialDays: plan.TrialDays,
            ContactSales: plan.ContactSales,
            AllowedBillingCycles: plan.AllowedBillingCycles ?? ["annually"],
            DefaultBillingCycle: plan.DefaultBillingCycle ?? "annually"
        );
    }

    // ============================================================================
    // Admin Methods Implementation
    // ============================================================================

    public async Task<AdminPlanListResponse> GetAllPlansForAdminAsync(PlanSearchParams searchParams)
    {
        var query = _dbContext.SubscriptionPlans
            .Where(p => p.DeletedAt == null);

        // Apply search filter
        if (!string.IsNullOrWhiteSpace(searchParams.Search))
        {
            var searchLower = searchParams.Search.ToLower();
            query = query.Where(p =>
                p.Code.ToLower().Contains(searchLower) ||
                p.Name.ToLower().Contains(searchLower) ||
                p.DisplayName.ToLower().Contains(searchLower));
        }

        // Apply active filter
        if (searchParams.IsActive.HasValue)
        {
            query = query.Where(p => p.IsActive == searchParams.IsActive.Value);
        }

        // Get total count
        var totalRecords = await query.CountAsync();

        // Apply sorting
        query = searchParams.SortBy.ToLower() switch
        {
            "code" => searchParams.SortDirection.ToLower() == "desc"
                ? query.OrderByDescending(p => p.Code)
                : query.OrderBy(p => p.Code),
            "name" => searchParams.SortDirection.ToLower() == "desc"
                ? query.OrderByDescending(p => p.Name)
                : query.OrderBy(p => p.Name),
            "createdat" => searchParams.SortDirection.ToLower() == "desc"
                ? query.OrderByDescending(p => p.CreatedAt)
                : query.OrderBy(p => p.CreatedAt),
            "sortorder" or _ => searchParams.SortDirection.ToLower() == "desc"
                ? query.OrderByDescending(p => p.SortOrder)
                : query.OrderBy(p => p.SortOrder)
        };

        // Apply pagination
        var plans = await query
            .Skip((searchParams.Page - 1) * searchParams.PageSize)
            .Take(searchParams.PageSize)
            .ToListAsync();

        // Get subscriber counts for each plan
        var planIds = plans.Select(p => p.Id).ToList();
        var subscriberCounts = await _dbContext.BillingSubscriptions
            .Where(s => planIds.Contains(s.PlanId) && s.Status == SubscriptionStatus.Active)
            .GroupBy(s => s.PlanId)
            .Select(g => new { PlanId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.PlanId, x => x.Count);

        var planItems = plans.Select(p => new AdminPlanListItem(
            Id: p.Id,
            Code: p.Code,
            Name: p.Name,
            DisplayName: p.DisplayName,
            PricingMonthly: p.PricingMonthly,
            PricingAnnually: p.PricingAnnually,
            Currency: p.Currency,
            IsActive: p.IsActive,
            IsPopular: p.IsPopular,
            SortOrder: p.SortOrder,
            SubscriberCount: subscriberCounts.GetValueOrDefault(p.Id, 0),
            CreatedAt: p.CreatedAt,
            UpdatedAt: p.UpdatedAt
        )).ToList();

        var totalPages = (int)Math.Ceiling(totalRecords / (double)searchParams.PageSize);

        return new AdminPlanListResponse(
            Plans: planItems,
            Pagination: new AdminPaginationDto(
                Page: searchParams.Page,
                PageSize: searchParams.PageSize,
                TotalRecords: totalRecords,
                TotalPages: totalPages
            )
        );
    }

    public async Task<AdminPlanDetailDto?> GetPlanDetailForAdminAsync(Guid planId)
    {
        var plan = await _dbContext.SubscriptionPlans
            .FirstOrDefaultAsync(p => p.Id == planId);

        if (plan == null)
            return null;

        // Get subscriber count
        var subscriberCount = await _dbContext.BillingSubscriptions
            .CountAsync(s => s.PlanId == planId && s.Status == SubscriptionStatus.Active);

        return new AdminPlanDetailDto(
            Id: plan.Id,
            Code: plan.Code,
            Name: plan.Name,
            DisplayName: plan.DisplayName,
            Description: plan.Description,
            PricingWeekly: plan.PricingWeekly,
            PricingMonthly: plan.PricingMonthly,
            PricingAnnually: plan.PricingAnnually,
            PerSeatWeekly: plan.PerSeatWeekly,
            PerSeatMonthly: plan.PerSeatMonthly,
            PerSeatAnnually: plan.PerSeatAnnually,
            Currency: plan.Currency,
            Limits: new PlanLimitsDto(
                NoticesPerMonth: plan.Limits.NoticesPerMonth,
                Users: plan.Limits.Users,
                StorageGb: plan.Limits.StorageGb,
                OrganizationsCount: plan.Limits.OrganizationsCount,
                AdditionalUsersAllowed: plan.Limits.AdditionalUsersAllowed,
                ApiCalls: plan.Limits.ApiCalls,
                GstinsAllowed: plan.Limits.GstinsAllowed
            ),
            Features: plan.Features,
            IsActive: plan.IsActive,
            IsPopular: plan.IsPopular,
            TrialDays: plan.TrialDays,
            SortOrder: plan.SortOrder,
            ContactSales: plan.ContactSales,
            StartingAt: plan.StartingAt,
            RazorpayPlanIdWeekly: plan.RazorpayPlanIdWeekly,
            RazorpayPlanIdMonthly: plan.RazorpayPlanIdMonthly,
            RazorpayPlanIdAnnually: plan.RazorpayPlanIdAnnually,
            AllowedBillingCycles: plan.AllowedBillingCycles,
            DefaultBillingCycle: plan.DefaultBillingCycle,
            IsCaOperatorPlan: plan.IsCaOperatorPlan,
            SubscriberCount: subscriberCount,
            CreatedAt: plan.CreatedAt,
            UpdatedAt: plan.UpdatedAt,
            DeletedAt: plan.DeletedAt
        );
    }

    public async Task<SubscriptionPlan> CreatePlanAsync(CreatePlanRequest request, Guid adminId)
    {
        // Validate unique plan code
        var existingPlan = await _dbContext.SubscriptionPlans
            .FirstOrDefaultAsync(p => p.Code == request.Code && p.DeletedAt == null);

        if (existingPlan != null)
        {
            throw new InvalidOperationException($"A plan with code '{request.Code}' already exists.");
        }

        var plan = new SubscriptionPlan
        {
            Id = Guid.NewGuid(),
            Code = request.Code,
            Name = request.Name,
            DisplayName = request.DisplayName,
            Description = request.Description,
            PricingWeekly = request.PricingWeekly,
            PricingMonthly = request.PricingMonthly,
            PricingAnnually = request.PricingAnnually,
            PerSeatWeekly = request.PerSeatWeekly,
            PerSeatMonthly = request.PerSeatMonthly,
            PerSeatAnnually = request.PerSeatAnnually,
            Currency = request.Currency,
            Limits = new PlanLimits
            {
                NoticesPerMonth = request.Limits.NoticesPerMonth,
                Users = request.Limits.Users,
                StorageGb = request.Limits.StorageGb,
                OrganizationsCount = request.Limits.OrganizationsCount,
                AdditionalUsersAllowed = request.Limits.AdditionalUsersAllowed,
                ApiCalls = request.Limits.ApiCalls,
                GstinsAllowed = request.Limits.GstinsAllowed
            },
            Features = request.Features,
            IsActive = request.IsActive,
            IsPopular = request.IsPopular,
            TrialDays = request.TrialDays,
            SortOrder = request.SortOrder,
            ContactSales = request.ContactSales,
            StartingAt = request.StartingAt,
            RazorpayPlanIdWeekly = request.RazorpayPlanIdWeekly,
            RazorpayPlanIdMonthly = request.RazorpayPlanIdMonthly,
            RazorpayPlanIdAnnually = request.RazorpayPlanIdAnnually,
            AllowedBillingCycles = request.AllowedBillingCycles,
            DefaultBillingCycle = request.DefaultBillingCycle,
            IsCaOperatorPlan = request.IsCaOperatorPlan,
            CreatedAt = DateTime.UtcNow
        };

        _dbContext.SubscriptionPlans.Add(plan);
        await _dbContext.SaveChangesAsync();

        await InvalidatePlansCacheAsync();

        _logger.LogInformation("Plan {PlanCode} created by admin {AdminId}", plan.Code, adminId);

        return plan;
    }

    public async Task<SubscriptionPlan> UpdatePlanAsync(Guid planId, UpdatePlanRequest request, Guid adminId)
    {
        var plan = await _dbContext.SubscriptionPlans
            .FirstOrDefaultAsync(p => p.Id == planId && p.DeletedAt == null);

        if (plan == null)
        {
            throw new InvalidOperationException($"Plan with ID '{planId}' not found.");
        }

        // Update fields if provided
        if (request.Name != null) plan.Name = request.Name;
        if (request.DisplayName != null) plan.DisplayName = request.DisplayName;
        if (request.Description != null) plan.Description = request.Description;
        if (request.PricingWeekly.HasValue) plan.PricingWeekly = request.PricingWeekly;
        if (request.PricingMonthly.HasValue) plan.PricingMonthly = request.PricingMonthly;
        if (request.PricingAnnually.HasValue) plan.PricingAnnually = request.PricingAnnually;
        if (request.PerSeatWeekly.HasValue) plan.PerSeatWeekly = request.PerSeatWeekly;
        if (request.PerSeatMonthly.HasValue) plan.PerSeatMonthly = request.PerSeatMonthly;
        if (request.PerSeatAnnually.HasValue) plan.PerSeatAnnually = request.PerSeatAnnually;
        if (request.Currency != null) plan.Currency = request.Currency;

        if (request.Limits != null)
        {
            plan.Limits = new PlanLimits
            {
                NoticesPerMonth = request.Limits.NoticesPerMonth,
                Users = request.Limits.Users,
                StorageGb = request.Limits.StorageGb,
                OrganizationsCount = request.Limits.OrganizationsCount,
                AdditionalUsersAllowed = request.Limits.AdditionalUsersAllowed,
                ApiCalls = request.Limits.ApiCalls,
                GstinsAllowed = request.Limits.GstinsAllowed
            };
        }

        if (request.Features != null) plan.Features = request.Features;
        if (request.IsActive.HasValue) plan.IsActive = request.IsActive.Value;
        if (request.IsPopular.HasValue) plan.IsPopular = request.IsPopular.Value;
        if (request.TrialDays.HasValue) plan.TrialDays = request.TrialDays.Value;
        if (request.SortOrder.HasValue) plan.SortOrder = request.SortOrder.Value;
        if (request.ContactSales.HasValue) plan.ContactSales = request.ContactSales.Value;
        if (request.StartingAt.HasValue) plan.StartingAt = request.StartingAt;
        if (request.RazorpayPlanIdWeekly != null) plan.RazorpayPlanIdWeekly = request.RazorpayPlanIdWeekly;
        if (request.RazorpayPlanIdMonthly != null) plan.RazorpayPlanIdMonthly = request.RazorpayPlanIdMonthly;
        if (request.RazorpayPlanIdAnnually != null) plan.RazorpayPlanIdAnnually = request.RazorpayPlanIdAnnually;
        if (request.AllowedBillingCycles != null) plan.AllowedBillingCycles = request.AllowedBillingCycles;
        if (request.DefaultBillingCycle != null) plan.DefaultBillingCycle = request.DefaultBillingCycle;
        if (request.IsCaOperatorPlan.HasValue) plan.IsCaOperatorPlan = request.IsCaOperatorPlan.Value;

        plan.UpdatedAt = DateTime.UtcNow;

        await _dbContext.SaveChangesAsync();
        await InvalidatePlansCacheAsync();

        // Organizations cache their feature lists separately from the plan catalog.
        var organizationIds = await _dbContext.BillingSubscriptions
            .Where(s => s.PlanId == planId && s.DeletedAt == null)
            .Select(s => s.OrganizationId)
            .Distinct()
            .ToListAsync();
        foreach (var organizationId in organizationIds)
            await _cache.RemoveAsync($"org_features:{organizationId}");

        _logger.LogInformation("Plan {PlanCode} updated by admin {AdminId}", plan.Code, adminId);

        return plan;
    }

    public async Task DeletePlanAsync(Guid planId, Guid adminId)
    {
        var plan = await _dbContext.SubscriptionPlans
            .FirstOrDefaultAsync(p => p.Id == planId && p.DeletedAt == null);

        if (plan == null)
        {
            throw new InvalidOperationException($"Plan with ID '{planId}' not found.");
        }

        // Soft delete
        plan.DeletedAt = DateTime.UtcNow;
        plan.UpdatedAt = DateTime.UtcNow;

        await _dbContext.SaveChangesAsync();
        await InvalidatePlansCacheAsync();

        _logger.LogInformation("Plan {PlanCode} deleted by admin {AdminId}", plan.Code, adminId);
    }

    public async Task<SubscriptionPlan> ActivatePlanAsync(Guid planId, Guid adminId)
    {
        var plan = await _dbContext.SubscriptionPlans
            .FirstOrDefaultAsync(p => p.Id == planId && p.DeletedAt == null);

        if (plan == null)
        {
            throw new InvalidOperationException($"Plan with ID '{planId}' not found.");
        }

        plan.IsActive = true;
        plan.UpdatedAt = DateTime.UtcNow;

        await _dbContext.SaveChangesAsync();
        await InvalidatePlansCacheAsync();

        _logger.LogInformation("Plan {PlanCode} activated by admin {AdminId}", plan.Code, adminId);

        return plan;
    }

    public async Task<SubscriptionPlan> DeactivatePlanAsync(Guid planId, Guid adminId)
    {
        var plan = await _dbContext.SubscriptionPlans
            .FirstOrDefaultAsync(p => p.Id == planId && p.DeletedAt == null);

        if (plan == null)
        {
            throw new InvalidOperationException($"Plan with ID '{planId}' not found.");
        }

        plan.IsActive = false;
        plan.UpdatedAt = DateTime.UtcNow;

        await _dbContext.SaveChangesAsync();
        await InvalidatePlansCacheAsync();

        _logger.LogInformation("Plan {PlanCode} deactivated by admin {AdminId}", plan.Code, adminId);

        return plan;
    }

    public async Task InvalidatePlansCacheAsync()
    {
        try
        {
            await _cache.RemoveAsync(PlansCacheKey);
            _logger.LogInformation("Plans cache invalidated");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to invalidate plans cache");
        }
    }

    // ============================================================================
    // Billing Cycle Helper Methods
    // ============================================================================

    /// <summary>
    /// Gets the price for a specific billing cycle.
    /// </summary>
    /// <param name="plan">The subscription plan.</param>
    /// <param name="billingCycle">The billing cycle (weekly, monthly, annually).</param>
    /// <returns>The price in paise, or null if not available for this cycle.</returns>
    public static int? GetPriceForCycle(SubscriptionPlan plan, string billingCycle)
    {
        return billingCycle switch
        {
            BillingCycle.Weekly => plan.PricingWeekly,
            BillingCycle.Monthly => plan.PricingMonthly,
            BillingCycle.Annually => plan.PricingAnnually,
            _ => throw new ArgumentException($"Invalid billing cycle: {billingCycle}", nameof(billingCycle))
        };
    }

    /// <summary>
    /// Gets the per-seat price for a specific billing cycle.
    /// </summary>
    /// <param name="plan">The subscription plan.</param>
    /// <param name="billingCycle">The billing cycle (weekly, monthly, annually).</param>
    /// <returns>The per-seat price in paise, or null if not available for this cycle.</returns>
    public static int? GetPerSeatPriceForCycle(SubscriptionPlan plan, string billingCycle)
    {
        return billingCycle switch
        {
            BillingCycle.Weekly => plan.PerSeatWeekly,
            BillingCycle.Monthly => plan.PerSeatMonthly,
            BillingCycle.Annually => plan.PerSeatAnnually,
            _ => throw new ArgumentException($"Invalid billing cycle: {billingCycle}", nameof(billingCycle))
        };
    }

    /// <summary>
    /// Validates if a billing cycle is allowed for a plan and returns the effective cycle.
    /// </summary>
    /// <param name="plan">The subscription plan.</param>
    /// <param name="requestedCycle">The requested billing cycle, or null for default.</param>
    /// <returns>The validated billing cycle to use.</returns>
    /// <exception cref="InvalidOperationException">If the requested cycle is not allowed for this plan.</exception>
    public static string ValidateBillingCycle(SubscriptionPlan plan, string? requestedCycle)
    {
        // Use default if not specified
        var effectiveCycle = requestedCycle ?? plan.DefaultBillingCycle;

        // Validate against allowed cycles
        if (!plan.AllowedBillingCycles.Contains(effectiveCycle))
        {
            throw new InvalidOperationException(
                $"Billing cycle '{effectiveCycle}' is not available for this plan. " +
                $"Available cycles: {string.Join(", ", plan.AllowedBillingCycles)}");
        }

        // Ensure pricing exists for this cycle
        var price = GetPriceForCycle(plan, effectiveCycle);
        if (price == null && !plan.ContactSales)
        {
            throw new InvalidOperationException(
                $"Pricing for billing cycle '{effectiveCycle}' is not configured for this plan.");
        }

        return effectiveCycle;
    }

    /// <summary>
    /// Gets the Razorpay plan ID for a specific billing cycle.
    /// </summary>
    /// <param name="plan">The subscription plan.</param>
    /// <param name="billingCycle">The billing cycle (weekly, monthly, annually).</param>
    /// <returns>The Razorpay plan ID, or null if not configured.</returns>
    public static string? GetRazorpayPlanId(SubscriptionPlan plan, string billingCycle)
    {
        return billingCycle switch
        {
            BillingCycle.Weekly => plan.RazorpayPlanIdWeekly,
            BillingCycle.Monthly => plan.RazorpayPlanIdMonthly,
            BillingCycle.Annually => plan.RazorpayPlanIdAnnually,
            _ => null
        };
    }
}
