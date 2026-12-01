using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;
using VentaMap.Data;
using VentaMap.Models;
using VentaMap.Services;
using VentaMap.ViewModels;

namespace VentaMap.Controllers;

[ApiController]
[Route("api/content")]
public partial class ContentController(
    PublicationService publicationService,
    ExchangeRateService exchangeRateService,
    PublicationAnalyticsService publicationAnalyticsService,
    PublicationGroupTypeService publicationGroupTypeService,
    PublicationCategoryService publicationCategoryService,
    PublicationCategoryFieldService publicationCategoryFieldService,
    ReportService reportService,
    FavoriteService favoriteService,
    PriceAlertService priceAlertService,
    SuggestionService suggestionService,
    CloudflareR2ImageStorageService imageStorageService,
    CurrentUserAccessor currentUserAccessor,
    NavigationLocalityService navigationLocalityService,
    ReviewService reviewService,
    VentaMapParameterService parameters,
    BillingService billingService,
    PricingService pricingService,
    SiteExperienceAnalyticsService siteExperienceAnalyticsService,
    VentaMapDbContext db,
    ILogger<ContentController> logger,
    ILogger<VideoUploadLog> videoUploadLogger,
    IConfiguration configuration) : Controller
{
    private const int MaxMapPublications = 250;
    private const int DefaultSearchRadiusKm = 60;
    private const int ExpandedSearchRadiusKm = 600;
    private const string AnonymousViewerCookieName = "ventamap.viewer";

    [HttpGet("home")]
    public async Task<IActionResult> Home([FromQuery] string? group = "Inmuebles", [FromQuery] string? mode = "Galeria", [FromQuery] string? query = null, [FromQuery] string? flash = null, [FromQuery] int? categoryId = null, [FromQuery] decimal? priceFrom = null, [FromQuery] decimal? priceTo = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        var includeDebug = await CanViewDebugPublicationsAsync();
        var selectedGroup = ParseGroupFilter(group);
        var selectedGroupName = selectedGroup?.ToDisplayName() ?? "Todos";
        var selectedMode = NormalizeBrowseMode(mode);
        var safePageSize = NormalizeTextPageSize(pageSize);
        var safePage = Math.Max(1, page);
        var publications = new List<Publication>();
        var expandedRadiusPublications = new List<Publication>();
        var totalResults = 0;
        var expandedRadiusTotalResults = 0;
        var effectiveLocality = await navigationLocalityService.GetEffectiveLocalityAsync(HttpContext);
        var userLocalityLabel = effectiveLocality?.DisplayLabel;
        var userLocalityLatitude = effectiveLocality?.Latitude;
        var userLocalityLongitude = effectiveLocality?.Longitude;
        var favoritePublicationIds = new HashSet<int>();
        var favoriteLists = new List<FavoriteListSummaryViewModel>();
        var filters = BuildSearchFilters(priceFrom, priceTo, Request.Query);
        if (filters.PriceCurrency != null && (filters.PriceFrom.HasValue || filters.PriceTo.HasValue)) { filters.ExchangeRate = await exchangeRateService.GetRateAsync(); ViewData["ExchangeRateUnavailable"] = filters.ExchangeRate == null; }
        filters.ExchangeRate ??= await exchangeRateService.GetRateAsync();
        var maxima = await publicationService.GetActiveMaxPricesAsync(selectedGroup, filters.Operation, includeDebug);
        var selectedPriceCurrency = filters.PriceCurrency ?? (selectedGroup == PublicationGroup.Inmuebles && (string.IsNullOrWhiteSpace(filters.Operation) || string.Equals(filters.Operation, "Venta", StringComparison.OrdinalIgnoreCase)) ? "USD" : "ARS");
        var arsMax = Math.Max(maxima.Ars, filters.ExchangeRate is decimal rate ? maxima.Usd * rate : 0m);
        var usdMax = Math.Max(maxima.Usd, filters.ExchangeRate is decimal usdRate ? maxima.Ars / usdRate : 0m);
        ViewData["PriceMaxArs"] = Math.Max(arsMax, 1m);
        ViewData["PriceMaxUsd"] = Math.Max(usdMax, 1m);
        ViewData["PriceExchangeRate"] = filters.ExchangeRate;
        ViewData["ExchangeRateUnavailable"] = filters.ExchangeRate == null;
        var priceSliderMax = NormalizePriceSliderMax(selectedPriceCurrency == "USD" ? usdMax : arsMax, filters);
        var requireLocalitySelection = effectiveLocality is null;
        var requiredFields = await GetRequiredFieldsForSearchGroupAsync(selectedGroup);
        var categoryOptions = selectedGroup is null
            ? []
            : await publicationCategoryService.GetActiveByGroupAsync(selectedGroup.Value);

        if (!requireLocalitySelection && selectedMode == "Texto")
        {
            totalResults = await publicationService.CountActivePublicationsAsync(
                selectedGroup,
                query,
                userLocalityLatitude,
                userLocalityLongitude,
                filters,
                includeDebug);
            var totalPages = Math.Max(1, (int)Math.Ceiling(totalResults / (double)safePageSize));
            safePage = Math.Min(safePage, totalPages);
            publications = await publicationService.SearchActivePublicationsPageAsync(
                selectedGroup,
                query,
                (safePage - 1) * safePageSize,
                safePageSize,
                userLocalityLatitude,
                userLocalityLongitude,
                filters,
                includeDebug);

            if (ShouldLoadExpandedRadiusFallback(filters, totalResults))
            {
                var expandedFilters = CloneFiltersWithRadius(filters, ExpandedSearchRadiusKm);
                expandedRadiusTotalResults = await publicationService.CountActivePublicationsAsync(
                    selectedGroup,
                    query,
                    userLocalityLatitude,
                    userLocalityLongitude,
                    expandedFilters,
                    includeDebug);
                if (expandedRadiusTotalResults > 0)
                {
                    expandedRadiusPublications = await publicationService.SearchActivePublicationsPageAsync(
                        selectedGroup,
                        query,
                        0,
                        safePageSize,
                        userLocalityLatitude,
                        userLocalityLongitude,
                        expandedFilters,
                        includeDebug);
                }
            }
        }
        else if (!requireLocalitySelection && selectedMode == "Mapa")
        {
            totalResults = await publicationService.CountActivePublicationsAsync(
                selectedGroup,
                query,
                userLocalityLatitude,
                userLocalityLongitude,
                filters,
                includeDebug);
            if (totalResults > 0)
            {
                publications = await publicationService.SearchActivePublicationsPageAsync(
                    selectedGroup,
                    query,
                    0,
                    MaxMapPublications,
                    userLocalityLatitude,
                    userLocalityLongitude,
                    filters,
                    includeDebug);
            }
            else if (ShouldLoadExpandedRadiusFallback(filters, totalResults))
            {
                var expandedFilters = CloneFiltersWithRadius(filters, ExpandedSearchRadiusKm);
                expandedRadiusTotalResults = await publicationService.CountActivePublicationsAsync(
                    selectedGroup,
                    query,
                    userLocalityLatitude,
                    userLocalityLongitude,
                    expandedFilters,
                    includeDebug);
                if (expandedRadiusTotalResults > 0)
                {
                    expandedRadiusPublications = await publicationService.SearchActivePublicationsPageAsync(
                        selectedGroup,
                        query,
                        0,
                        safePageSize,
                        userLocalityLatitude,
                        userLocalityLongitude,
                        expandedFilters,
                        includeDebug);
                }
            }
        }

        if (currentUserAccessor.UserId is int currentUserId)
        {
            favoritePublicationIds = await favoriteService.GetFavoritePublicationIdsAsync(currentUserId, publications
                .Select(x => x.Id)
                .Concat(expandedRadiusPublications.Select(x => x.Id))
                .Distinct());
            favoriteLists = await favoriteService.GetListSummariesAsync(currentUserId);
        }

        var computedTotalPages = selectedMode == "Texto"
            ? Math.Max(1, (int)Math.Ceiling(totalResults / (double)safePageSize))
            : (publications.Count > 0 ? 1 : 0);
        var model = new HomeContentViewModel
        {
            Group = selectedGroupName,
            GroupOptions = await GetBrowseGroupOptionsAsync(),
            CategoryOptions = categoryOptions,
            SelectedCategoryId = filters.CategoryId,
            Mode = selectedMode,
            Query = query,
            Operation = filters.Operation,
            PriceFrom = filters.PriceFrom,
            PriceTo = filters.PriceTo,
            RadiusKm = filters.RadiusKm,
            PriceSliderMax = priceSliderMax,
            RequiredFilterFields = requiredFields,
            SelectedFieldFilters = filters.FieldFilters,
            Publications = publications,
            ExpandedRadiusPublications = expandedRadiusPublications,
            Page = safePage,
            PageSize = safePageSize,
            TotalResults = totalResults,
            TotalPages = computedTotalPages,
            ExpandedRadiusTotalResults = expandedRadiusTotalResults,
            ExpandedRadiusKm = expandedRadiusPublications.Count > 0 ? ExpandedSearchRadiusKm : null,
            UserLocalityLabel = userLocalityLabel,
            UserLocalityLatitude = userLocalityLatitude,
            UserLocalityLongitude = userLocalityLongitude,
            RequireLocalitySelection = requireLocalitySelection,
            CanManageFavorites = currentUserAccessor.IsAuthenticated,
            IsPaidSiteEnabled = await parameters.GetBoolAsync(VentaMapParameterService.PaidSiteEnabled, fallback: false),
            FavoritePublicationIds = favoritePublicationIds,
            FavoriteLists = favoriteLists,
            MapStyleUrl = configuration["Map:StyleUrl"] ?? string.Empty,
            MapTilesUrlTemplate = configuration["Map:TilesUrlTemplate"] ?? string.Empty,
            MapAttributionHtml = configuration["Map:AttributionHtml"] ?? string.Empty,
            MapGeocodingSearchUrlTemplate = configuration["Map:GeocodingSearchUrlTemplate"] ?? string.Empty,
            MapReverseGeocodingUrlTemplate = configuration["Map:ReverseGeocodingUrlTemplate"] ?? string.Empty,
            FlashMessage = flash,
            GalleryApiEndpoint = BuildGalleryApiEndpoint(selectedGroupName, query, filters, includeDebug),
            MapMarkersApiEndpoint = BuildMapMarkersApiEndpoint(selectedGroupName, query, filters, includeDebug),
            MarkersJson = JsonSerializer.Serialize(publications
                .Where(x => x.Latitude.HasValue && x.Longitude.HasValue && !x.HideFromMap)
                .Select(x => new
                {
                    id = x.Id,
                    code = x.ToAdCode(),
                    groupName = x.Group,
                    videoUrl = x.PrimaryVideoUrl,
                    isVideoPrimary = x.IsVideoPrimary,
                    title = x.Title,
                    shortDescription = x.ShortDescription,
                    locality = x.Locality,
                    isFavorite = favoritePublicationIds.Contains(x.Id),
                    image = x.ImageList.FirstOrDefault(),
                    images = x.ImageList.Take(31).ToList(),
                    operationLabel = x.OperationType.HasValue ? x.OperationType.Value.ToDisplayName() : null,
                    categoryLabel = x.Category != null ? x.Category.Name : null,
                    advertiserName = x.User?.IsCompany == true
                        ? (x.User.CompanyName ?? x.ContactName)
                        : (x.User?.Name ?? x.ContactName),
                    advertiserLogoUrl = x.User?.IsCompany == true ? x.User.CompanyLogoUrl : null,
                    companyCatalogUrl = x.User?.IsCompany == true && !string.IsNullOrWhiteSpace(x.User.CompanySlug)
                        ? $"/catalogo/{x.User.CompanySlug}"
                        : null,
                    detailsUrl = BuildPublicationDetailsUrl(x.Id, includeDebug),
                    lat = x.Latitude,
                    lng = x.Longitude,
                    price = FormatPublicationPrice(x.Currency, x.Price, x.OperationType, "N0"),
                    priceTooltip = FormatPublicationPrice(x.Currency, x.Price, x.OperationType, "N0")
                }))
        };

        return PartialView("~/Views/Content/Home.cshtml", model);
    }

    [HttpGet("browse")]
    public async Task<IActionResult> Browse([FromQuery] string? group = "Inmuebles", [FromQuery] string? mode = "Galeria", [FromQuery] string? query = null, [FromQuery] string? flash = null, [FromQuery] int? categoryId = null, [FromQuery] decimal? priceFrom = null, [FromQuery] decimal? priceTo = null, [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        var includeDebug = await CanViewDebugPublicationsAsync();
        var selectedGroup = ParseGroupFilter(group);
        var selectedGroupName = selectedGroup?.ToDisplayName() ?? "Todos";
        var selectedMode = NormalizeBrowseMode(mode);
        var safePageSize = NormalizeTextPageSize(pageSize);
        var safePage = Math.Max(1, page);
        var publications = new List<Publication>();
        var expandedRadiusPublications = new List<Publication>();
        var totalResults = 0;
        var expandedRadiusTotalResults = 0;
        var effectiveLocality = await navigationLocalityService.GetEffectiveLocalityAsync(HttpContext);
        var userLocalityLabel = effectiveLocality?.DisplayLabel;
        var userLocalityLatitude = effectiveLocality?.Latitude;
        var userLocalityLongitude = effectiveLocality?.Longitude;
        var favoritePublicationIds = new HashSet<int>();
        var favoriteLists = new List<FavoriteListSummaryViewModel>();
        var filters = BuildSearchFilters(priceFrom, priceTo, Request.Query);
        if (filters.PriceCurrency != null && (filters.PriceFrom.HasValue || filters.PriceTo.HasValue)) { filters.ExchangeRate = await exchangeRateService.GetRateAsync(); ViewData["ExchangeRateUnavailable"] = filters.ExchangeRate == null; }
        filters.ExchangeRate ??= await exchangeRateService.GetRateAsync();
        var maxima = await publicationService.GetActiveMaxPricesAsync(selectedGroup, filters.Operation, includeDebug);
        var selectedPriceCurrency = filters.PriceCurrency ?? (selectedGroup == PublicationGroup.Inmuebles && (string.IsNullOrWhiteSpace(filters.Operation) || string.Equals(filters.Operation, "Venta", StringComparison.OrdinalIgnoreCase)) ? "USD" : "ARS");
        var arsMax = Math.Max(maxima.Ars, filters.ExchangeRate is decimal rate ? maxima.Usd * rate : 0m);
        var usdMax = Math.Max(maxima.Usd, filters.ExchangeRate is decimal usdRate ? maxima.Ars / usdRate : 0m);
        ViewData["PriceMaxArs"] = Math.Max(arsMax, 1m);
        ViewData["PriceMaxUsd"] = Math.Max(usdMax, 1m);
        ViewData["PriceExchangeRate"] = filters.ExchangeRate;
        ViewData["ExchangeRateUnavailable"] = filters.ExchangeRate == null;
        var priceSliderMax = NormalizePriceSliderMax(selectedPriceCurrency == "USD" ? usdMax : arsMax, filters);
        var requireLocalitySelection = effectiveLocality is null;
        var requiredFields = await GetRequiredFieldsForSearchGroupAsync(selectedGroup);
        var categoryOptions = selectedGroup is null
            ? []
            : await publicationCategoryService.GetActiveByGroupAsync(selectedGroup.Value);

        if (!requireLocalitySelection && selectedMode == "Texto")
        {
            totalResults = await publicationService.CountActivePublicationsAsync(
                selectedGroup,
                query,
                userLocalityLatitude,
                userLocalityLongitude,
                filters,
                includeDebug);
            var totalPages = Math.Max(1, (int)Math.Ceiling(totalResults / (double)safePageSize));
            safePage = Math.Min(safePage, totalPages);
            publications = await publicationService.SearchActivePublicationsPageAsync(
                selectedGroup,
                query,
                (safePage - 1) * safePageSize,
                safePageSize,
                userLocalityLatitude,
                userLocalityLongitude,
                filters,
                includeDebug);

            if (ShouldLoadExpandedRadiusFallback(filters, totalResults))
            {
                var expandedFilters = CloneFiltersWithRadius(filters, ExpandedSearchRadiusKm);
                expandedRadiusTotalResults = await publicationService.CountActivePublicationsAsync(
                    selectedGroup,
                    query,
                    userLocalityLatitude,
                    userLocalityLongitude,
                    expandedFilters,
                    includeDebug);
                if (expandedRadiusTotalResults > 0)
                {
                    expandedRadiusPublications = await publicationService.SearchActivePublicationsPageAsync(
                        selectedGroup,
                        query,
                        0,
                        safePageSize,
                        userLocalityLatitude,
                        userLocalityLongitude,
                        expandedFilters,
                        includeDebug);
                }
            }
        }
        else if (!requireLocalitySelection && selectedMode == "Mapa")
        {
            totalResults = await publicationService.CountActivePublicationsAsync(
                selectedGroup,
                query,
                userLocalityLatitude,
                userLocalityLongitude,
                filters,
                includeDebug);
            if (totalResults > 0)
            {
                publications = await publicationService.SearchActivePublicationsPageAsync(
                    selectedGroup,
                    query,
                    0,
                    MaxMapPublications,
                    userLocalityLatitude,
                    userLocalityLongitude,
                    filters,
                    includeDebug);
            }
            else if (ShouldLoadExpandedRadiusFallback(filters, totalResults))
            {
                var expandedFilters = CloneFiltersWithRadius(filters, ExpandedSearchRadiusKm);
                expandedRadiusTotalResults = await publicationService.CountActivePublicationsAsync(
                    selectedGroup,
                    query,
                    userLocalityLatitude,
                    userLocalityLongitude,
                    expandedFilters,
                    includeDebug);
                if (expandedRadiusTotalResults > 0)
                {
                    expandedRadiusPublications = await publicationService.SearchActivePublicationsPageAsync(
                        selectedGroup,
                        query,
                        0,
                        safePageSize,
                        userLocalityLatitude,
                        userLocalityLongitude,
                        expandedFilters,
                        includeDebug);
                }
            }
        }

        if (currentUserAccessor.UserId is int currentUserId)
        {
            favoritePublicationIds = await favoriteService.GetFavoritePublicationIdsAsync(currentUserId, publications
                .Select(x => x.Id)
                .Concat(expandedRadiusPublications.Select(x => x.Id))
                .Distinct());
            favoriteLists = await favoriteService.GetListSummariesAsync(currentUserId);
        }

        var computedTotalPages = selectedMode == "Texto"
            ? Math.Max(1, (int)Math.Ceiling(totalResults / (double)safePageSize))
            : (publications.Count > 0 ? 1 : 0);
        var model = new HomeContentViewModel
        {
            Group = selectedGroupName,
            GroupOptions = await GetBrowseGroupOptionsAsync(),
            CategoryOptions = categoryOptions,
            SelectedCategoryId = filters.CategoryId,
            Mode = selectedMode,
            Query = query,
            Operation = filters.Operation,
            PriceFrom = filters.PriceFrom,
            PriceTo = filters.PriceTo,
            RadiusKm = filters.RadiusKm,
            PriceSliderMax = priceSliderMax,
            RequiredFilterFields = requiredFields,
            SelectedFieldFilters = filters.FieldFilters,
            Publications = publications,
            ExpandedRadiusPublications = expandedRadiusPublications,
            Page = safePage,
            PageSize = safePageSize,
            TotalResults = totalResults,
            TotalPages = computedTotalPages,
            ExpandedRadiusTotalResults = expandedRadiusTotalResults,
            ExpandedRadiusKm = expandedRadiusPublications.Count > 0 ? ExpandedSearchRadiusKm : null,
            UserLocalityLabel = userLocalityLabel,
            UserLocalityLatitude = userLocalityLatitude,
            UserLocalityLongitude = userLocalityLongitude,
            RequireLocalitySelection = requireLocalitySelection,
            CanManageFavorites = currentUserAccessor.IsAuthenticated,
            IsPaidSiteEnabled = await parameters.GetBoolAsync(VentaMapParameterService.PaidSiteEnabled, fallback: false),
            FavoritePublicationIds = favoritePublicationIds,
            FavoriteLists = favoriteLists,
            MapStyleUrl = configuration["Map:StyleUrl"] ?? string.Empty,
            MapTilesUrlTemplate = configuration["Map:TilesUrlTemplate"] ?? string.Empty,
            MapAttributionHtml = configuration["Map:AttributionHtml"] ?? string.Empty,
            MapGeocodingSearchUrlTemplate = configuration["Map:GeocodingSearchUrlTemplate"] ?? string.Empty,
            MapReverseGeocodingUrlTemplate = configuration["Map:ReverseGeocodingUrlTemplate"] ?? string.Empty,
            FlashMessage = flash,
            GalleryApiEndpoint = BuildGalleryApiEndpoint(selectedGroupName, query, filters, includeDebug),
            MapMarkersApiEndpoint = BuildMapMarkersApiEndpoint(selectedGroupName, query, filters, includeDebug),
            MarkersJson = JsonSerializer.Serialize(publications
                .Where(x => x.Latitude.HasValue && x.Longitude.HasValue && !x.HideFromMap)
                .Select(x => new
                {
                    id = x.Id,
                    code = x.ToAdCode(),
                    groupName = x.Group,
                    videoUrl = x.PrimaryVideoUrl,
                    isVideoPrimary = x.IsVideoPrimary,
                    title = x.Title,
                    shortDescription = x.ShortDescription,
                    locality = x.Locality,
                    isFavorite = favoritePublicationIds.Contains(x.Id),
                    image = x.ImageList.FirstOrDefault(),
                    images = x.ImageList.Take(31).ToList(),
                    operationLabel = x.OperationType.HasValue ? x.OperationType.Value.ToDisplayName() : null,
                    categoryLabel = x.Category != null ? x.Category.Name : null,
                    advertiserName = x.User?.IsCompany == true
                        ? (x.User.CompanyName ?? x.ContactName)
                        : (x.User?.Name ?? x.ContactName),
                    advertiserLogoUrl = x.User?.IsCompany == true ? x.User.CompanyLogoUrl : null,
                    companyCatalogUrl = x.User?.IsCompany == true && !string.IsNullOrWhiteSpace(x.User.CompanySlug)
                        ? $"/catalogo/{x.User.CompanySlug}"
                        : null,
                    detailsUrl = BuildPublicationDetailsUrl(x.Id, includeDebug),
                    lat = x.Latitude,
                    lng = x.Longitude,
                    price = FormatPublicationPrice(x.Currency, x.Price, x.OperationType, "N0"),
                    priceTooltip = FormatPublicationPrice(x.Currency, x.Price, x.OperationType, "N0")
                }))
        };

        return PartialView("~/Views/Content/Browse.cshtml", model);
    }

    [HttpGet("price-range")]
    public async Task<IActionResult> PriceRange([FromQuery] string? group, [FromQuery] string? operation)
    {
        var includeDebug = await CanViewDebugPublicationsAsync();
        var maxima = await publicationService.GetActiveMaxPricesAsync(ParseGroupFilter(group), operation, includeDebug);
        var rate = await exchangeRateService.GetRateAsync();
        return Ok(new {
            ars = Math.Max(maxima.Ars, rate is decimal r ? maxima.Usd * r : 0m),
            usd = Math.Max(maxima.Usd, rate is decimal usdRate ? maxima.Ars / usdRate : 0m),
            rate
        });
    }

    [HttpGet("gallery-items")]
    public async Task<IActionResult> GalleryItems([FromQuery] string? group = "Inmuebles", [FromQuery] string? query = null, [FromQuery] int? categoryId = null, [FromQuery] decimal? priceFrom = null, [FromQuery] decimal? priceTo = null, [FromQuery] int offset = 0, [FromQuery] int limit = 20, [FromQuery] int mixSeed = 0)
    {
        var includeDebug = await CanViewDebugPublicationsAsync();
        var effectiveLocality = await navigationLocalityService.GetEffectiveLocalityAsync(HttpContext);
        var selectedGroup = ParseGroupFilter(group);
        var safeOffset = Math.Max(0, offset);
        var safeLimit = Math.Clamp(limit, 1, 60);
        var filters = BuildSearchFilters(priceFrom, priceTo, Request.Query);
        if (filters.PriceCurrency != null && (filters.PriceFrom.HasValue || filters.PriceTo.HasValue)) { filters.ExchangeRate = await exchangeRateService.GetRateAsync(); ViewData["ExchangeRateUnavailable"] = filters.ExchangeRate == null; }
        var items = selectedGroup is null
            ? await SearchMixedGalleryPageAsync(query, safeOffset, safeLimit + 1,
                effectiveLocality?.Latitude, effectiveLocality?.Longitude, filters, includeDebug, mixSeed)
            : await publicationService.SearchActivePublicationsPageAsync(
            selectedGroup,
            query,
            safeOffset,
            safeLimit + 1,
            effectiveLocality?.Latitude,
            effectiveLocality?.Longitude,
            filters,
            includeDebug);
        var insideCount = await publicationService.CountActivePublicationsAsync(selectedGroup, query,
            effectiveLocality?.Latitude, effectiveLocality?.Longitude, filters, includeDebug);
        var expandedStartIndex = -1;
        var expandedRadiusTotalResults = 0;
        var payloadItems = items.Take(safeLimit).ToList();
        var hasMore = items.Count > safeLimit;
        if (insideCount < 100
            && effectiveLocality?.Latitude != null && effectiveLocality?.Longitude != null
            && filters.RadiusKm is > 0 and < ExpandedSearchRadiusKm
            && filters.North is null && filters.South is null && filters.East is null && filters.West is null)
        {
            var expandedFilters = CloneFiltersWithRadius(filters, ExpandedSearchRadiusKm);
            var expandedCount = await publicationService.CountActivePublicationsAsync(
                selectedGroup,
                query,
                effectiveLocality?.Latitude,
                effectiveLocality?.Longitude,
                expandedFilters,
                includeDebug);
            expandedRadiusTotalResults = Math.Max(0, expandedCount - insideCount);
            var outsideOffset = Math.Max(0, safeOffset - insideCount);
            var remaining = safeLimit - payloadItems.Count;
            if (remaining > 0 && outsideOffset < expandedRadiusTotalResults)
            {
                var outside = await publicationService.SearchActivePublicationsPageAsync(
                    selectedGroup,
                    query,
                    insideCount + outsideOffset,
                    remaining + 1,
                    effectiveLocality?.Latitude,
                    effectiveLocality?.Longitude,
                    expandedFilters,
                    includeDebug);
                expandedStartIndex = payloadItems.Count;
                payloadItems.AddRange(outside.Take(remaining));
                hasMore = outside.Count > remaining;
            }
            else if (safeOffset + payloadItems.Count >= insideCount && expandedRadiusTotalResults > outsideOffset)
                hasMore = true;
        }
        var favoritePublicationIds = currentUserAccessor.UserId is int currentUserId
            ? await favoriteService.GetFavoritePublicationIdsAsync(currentUserId, payloadItems.Select(x => x.Id))
            : [];
        var payload = payloadItems
            .Select(item => MapGalleryItem(item, favoritePublicationIds.Contains(item.Id), includeDebug))
            .ToList();

        return Ok(new
        {
            items = payload,
            hasMore,
            nextOffset = safeOffset + payload.Count,
            expandedStartIndex,
            expandedRadiusKm = ExpandedSearchRadiusKm,
            expandedRadiusTotalResults
        });
    }

    private async Task<List<Publication>> SearchMixedGalleryPageAsync(
        string? query, int offset, int take, double? latitude, double? longitude,
        PublicationSearchFilters filters, bool includeDebug, int seed)
    {
        var queues = new List<Queue<Publication>>();
        var requestedCount = (int)Math.Min((long)offset + take, int.MaxValue);
        foreach (var group in Enum.GetValues<PublicationGroup>())
        {
            var publications = await publicationService.SearchActivePublicationsPageAsync(
                group, query, 0, requestedCount, latitude, longitude, filters, includeDebug);
            if (publications.Count > 0)
                queues.Add(new Queue<Publication>(publications));
        }

        var random = new Random(seed);
        var result = new List<Publication>(take);
        var position = 0;
        while (queues.Count > 0 && result.Count < take)
        {
            foreach (var queue in queues.OrderBy(_ => random.Next()).ToList())
            {
                var publication = queue.Dequeue();
                if (position++ >= offset)
                    result.Add(publication);
                if (result.Count == take)
                    break;
            }
            queues.RemoveAll(queue => queue.Count == 0);
        }
        return result;
    }

    [HttpGet("map-markers")]
    public async Task<IActionResult> MapMarkers([FromQuery] string? group = "Inmuebles", [FromQuery] string? query = null, [FromQuery] int? categoryId = null, [FromQuery] decimal? priceFrom = null, [FromQuery] decimal? priceTo = null, [FromQuery] double? north = null, [FromQuery] double? south = null, [FromQuery] double? east = null, [FromQuery] double? west = null)
    {
        var includeDebug = await CanViewDebugPublicationsAsync();
        var effectiveLocality = await navigationLocalityService.GetEffectiveLocalityAsync(HttpContext);
        var selectedGroup = ParseGroupFilter(group);
        var filters = BuildSearchFilters(priceFrom, priceTo, Request.Query);
        if (filters.PriceCurrency != null && (filters.PriceFrom.HasValue || filters.PriceTo.HasValue)) { filters.ExchangeRate = await exchangeRateService.GetRateAsync(); ViewData["ExchangeRateUnavailable"] = filters.ExchangeRate == null; }
        filters.North = north;
        filters.South = south;
        filters.East = east;
        filters.West = west;

        // Cuando el mapa informa un rectángulo visible, ese rectángulo pasa a
        // ser el criterio geográfico. El radio de la localidad sólo se usa
        // para la carga inicial de la vista; mantenerlo aquí haría que un
        // anuncio dentro del mapa, pero fuera de la localidad original,
        // nunca pudiera aparecer.
        var hasViewportBounds = north.HasValue && south.HasValue && east.HasValue && west.HasValue;

        var limitedPublications = await publicationService.SearchActivePublicationsPageAsync(
            selectedGroup,
            query,
            0,
            MaxMapPublications,
            hasViewportBounds ? null : effectiveLocality?.Latitude,
            hasViewportBounds ? null : effectiveLocality?.Longitude,
            filters,
            includeDebug);
        var favoritePublicationIds = currentUserAccessor.UserId is int currentUserId
            ? await favoriteService.GetFavoritePublicationIdsAsync(currentUserId, limitedPublications.Select(x => x.Id))
            : [];

        return Ok(new
        {
            items = limitedPublications
                .Where(item => !item.HideFromMap)
                .Select(item => new
                {
                    id = item.Id,
                    code = item.ToAdCode(),
                    groupName = item.Group,
                    videoUrl = item.PrimaryVideoUrl,
                    isVideoPrimary = item.IsVideoPrimary,
                    title = item.Title,
                    shortDescription = item.ShortDescription,
                    locality = item.Locality,
                    isFavorite = favoritePublicationIds.Contains(item.Id),
                    image = item.ImageList.FirstOrDefault(),
                    images = item.ImageList.Take(31).ToList(),
                    operationLabel = item.OperationType.HasValue ? item.OperationType.Value.ToDisplayName() : null,
                    categoryLabel = item.Category != null ? item.Category.Name : null,
                    advertiserName = item.User?.IsCompany == true
                        ? (item.User.CompanyName ?? item.ContactName)
                        : (item.User?.Name ?? item.ContactName),
                    advertiserLogoUrl = item.User?.IsCompany == true ? item.User.CompanyLogoUrl : null,
                    companyCatalogUrl = item.User?.IsCompany == true && !string.IsNullOrWhiteSpace(item.User.CompanySlug)
                        ? $"/catalogo/{item.User.CompanySlug}"
                        : null,
                    detailsUrl = BuildPublicationDetailsUrl(item.Id, includeDebug),
                    lat = item.Latitude,
                    lng = item.Longitude,
                    price = FormatPublicationPrice(item.Currency, item.Price, item.OperationType, "N0"),
                    priceTooltip = FormatPublicationPrice(item.Currency, item.Price, item.OperationType, "N0")
                })
        });
    }

    [HttpGet("favorite-lists")]
    public async Task<IActionResult> FavoriteLists()
    {
        if (currentUserAccessor.UserId is not int userId)
        {
            return Unauthorized(new { message = "Tenes que iniciar sesion para usar favoritos." });
        }

        var lists = await favoriteService.GetListSummariesAsync(userId);
        return Ok(new { lists });
    }

    [HttpGet("favorite-lists/{listId:int}")]
    public async Task<IActionResult> FavoriteListItems(int listId)
    {
        if (currentUserAccessor.UserId is not int userId)
        {
            return Unauthorized(new { message = "Tenes que iniciar sesion para usar favoritos." });
        }

        var includeDebug = await CanViewDebugPublicationsAsync();
        var result = await favoriteService.GetListContentAsync(userId, listId, includeDebug);
        if (result is null)
        {
            return NotFound(new { message = "La lista no existe." });
        }

        var (summary, publications) = result.Value;
        return Ok(new
        {
            list = summary,
            items = publications.Select(item => MapGalleryItem(item, true, includeDebug)).ToList()
        });
    }

    [HttpPost("favorites")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> AddFavorite([FromBody] AddFavoriteRequest request)
    {
        if (currentUserAccessor.UserId is not int userId)
        {
            return Unauthorized(new { message = "Tenes que iniciar sesion para guardar favoritos." });
        }

        if (request.PublicationId <= 0)
        {
            return BadRequest(new { message = "El anuncio indicado no es valido." });
        }

        try
        {
            var result = await favoriteService.AddFavoriteAsync(
                userId,
                request.PublicationId,
                request.ListId,
                request.NewListName,
                request.SuggestedListName);

            return Ok(new
            {
                message = result.Added
                    ? $"Guardado en {result.List.Name}."
                    : $"El anuncio ya estaba en {result.List.Name}.",
                listId = result.List.Id,
                listName = result.List.Name
            });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPost("suggestions")]
    public async Task<IActionResult> SubmitSuggestion([FromBody] SubmitSuggestionRequest request)
    {
        if (!ModelState.IsValid)
        {
            logger.LogWarning("CreatePublication rejected by model validation for user {UserId}. Errors: {@Errors}", currentUserAccessor.UserId, ModelStateToFieldErrors(ModelState));
            return BadRequest(new { message = "Escribe una sugerencia válida." });
        }

        ApplicationUser? user = null;
        if (currentUserAccessor.UserId is int userId)
        {
            user = await db.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == userId);
        }

        var result = await suggestionService.SubmitAsync(
            user?.Id,
            user?.Name,
            user?.Email,
            request.Message);

        if (!result.Success)
        {
            return BadRequest(new { message = result.Message });
        }

        return Ok(new { message = result.Message });
    }

    [HttpPost("visitor-events")]
    public async Task<IActionResult> TrackVisitorEvent([FromBody] VisitorExperienceEventRequest request)
    {
        await siteExperienceAnalyticsService.TrackAsync(HttpContext, request.EventName, request.Button, request.Route);
        return NoContent();
    }

    [HttpGet("trash")]
    public async Task<IActionResult> Trash()
    {
        var model = new TrashContentViewModel
        {
            Publications = await publicationService.GetModerationQueueAsync()
        };

        return PartialView("~/Views/Content/Trash.cshtml", model);
    }

    [HttpGet("details/{id:int}")]
    public async Task<IActionResult> Details(int id)
    {
        var includeDebug = await CanViewDebugPublicationsAsync();
        var publication = await publicationService.GetByIdAsync(id, includeDebug);
        var isOwnerPreview = string.Equals(Request.Query["ownerView"], "1", StringComparison.Ordinal);

        if (publication is not null
            && publication.IsActive
            && (publication.ExpiresAtUtc is null || publication.ExpiresAtUtc > DateTime.UtcNow)
            && !isOwnerPreview)
        {
            await publicationAnalyticsService.TrackUniqueOpenAsync(
                publication.Id,
                publication.UserId,
                currentUserAccessor.UserId,
                GetOrCreateAnonymousViewerFingerprint());
        }

        var advertiserReviews = publication?.UserId is int advertiserUserId
            ? await reviewService.GetUserSummaryAsync(advertiserUserId, ReviewRoles.Advertiser)
            : null;
        var mapLocationLabel = publication is not null
            && publication.Latitude.HasValue
            && publication.Longitude.HasValue
            && !publication.HideFromMap
            ? await ResolveMapLocationLabelAsync(publication)
            : null;
        var model = new PublicationDetailsContentViewModel
        {
            Publication = publication,
            MapStyleUrl = configuration["Map:StyleUrl"] ?? string.Empty,
            MapTilesUrlTemplate = configuration["Map:TilesUrlTemplate"] ?? string.Empty,
            MapAttributionHtml = configuration["Map:AttributionHtml"] ?? string.Empty,
            MapLocationLabel = mapLocationLabel,
            IsAuthenticated = currentUserAccessor.IsAuthenticated,
            CurrentUserId = currentUserAccessor.UserId,
            IsPriceAlertSubscribed = publication is not null && currentUserAccessor.UserId is int userId && await priceAlertService.IsSubscribedAsync(userId, publication.Id),
            AdvertiserReviews = advertiserReviews
        };

        return PartialView("~/Views/Content/Details.cshtml", model);
    }

    [HttpPost("price-alerts")]
    public async Task<IActionResult> SubscribePriceAlert([FromBody] AddFavoriteRequest request)
    {
        if (currentUserAccessor.UserId is not int userId)
            return Unauthorized(new { message = "Tenés que iniciar sesión para recibir alertas de precio." });
        var result = await priceAlertService.ToggleAsync(userId, request.PublicationId);
        return result.Found
            ? Ok(new { isSubscribed = result.IsSubscribed, message = result.IsSubscribed ? "Te avisaremos por correo si baja el precio." : "La alerta de precio fue desactivada." })
            : NotFound(new { message = "El anuncio ya no está disponible." });
    }

    private async Task<string?> ResolveMapLocationLabelAsync(Publication publication)
    {
        var localities = await db.ArgentineLocalities
            .AsNoTracking()
            .Where(x => x.IsActive)
            .ToListAsync();

        var nearest = localities
            .OrderBy(x => Math.Pow(x.Latitude - publication.Latitude!.Value, 2)
                + Math.Pow(x.Longitude - publication.Longitude!.Value, 2))
            .FirstOrDefault();
        var locality = string.IsNullOrWhiteSpace(publication.Locality)
            ? nearest?.Locality
            : publication.Locality.Trim();
        var province = nearest?.Province;

        if (string.IsNullOrWhiteSpace(locality))
        {
            return null;
        }

        var parts = new[] { locality, province }
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return string.Join(", ", parts);
    }

    [HttpGet("create")]
    public async Task<IActionResult> Create()
    {
        var user = await LoadCurrentUserAsync();
        var suggestedLabel = user?.ArgentineLocality is null
            ? null
            : $"{user.ArgentineLocality.Locality}, {user.ArgentineLocality.Province}, Argentina";
        var defaultGroup = PublicationGroup.Inmuebles;
        var categories = await publicationCategoryService.GetActiveByGroupAsync(defaultGroup);
        var input = new PublicationCreateRequest
        {
            Group = defaultGroup,
            CategoryId = 0,
            Currency = "AR$",
            ContactName = user?.Name ?? string.Empty,
            ContactPhone = user?.Phone ?? string.Empty,
            ContactEmail = user?.Email,
            Locality = user?.ArgentineLocality?.Locality ?? string.Empty,
            Address = suggestedLabel,
            Latitude = null,
            Longitude = null,
            NoLocation = false
        };

        var model = new CreatePublicationContentViewModel
        {
            Input = input,
            GroupOptions = await publicationGroupTypeService.GetActiveAsync(),
            Categories = categories,
            IsAuthenticated = currentUserAccessor.IsAuthenticated,
            RequiresLogin = !currentUserAccessor.IsAuthenticated,
            CurrentUserName = user?.Name ?? User.Identity?.Name,
            CurrentUserEmail = user?.Email,
            CurrentUserPhone = user?.Phone,
            SuggestedLocalityLabel = suggestedLabel,
            SuggestedMapLatitude = user?.ArgentineLocality?.Latitude,
            SuggestedMapLongitude = user?.ArgentineLocality?.Longitude,
            PublishingBlocked = user is not null && !user.CanPublish,
            PublishingBlockedMessage = user is not null && !user.CanPublish
                ? "Tu cuenta no puede publicar nuevos anuncios hasta que un administrador revise el anuncio denunciado."
                : null,
            IsPaidSiteEnabled = await parameters.GetBoolAsync(VentaMapParameterService.PaidSiteEnabled, fallback: false),
            IsCompanyAccount = user?.IsCompany == true,
            IsBillingExempt = user?.IsBillingExempt == 1,
            IsBillingForced = user?.IsBillingExempt == 2,
            ShowPublicationChargeEstimator = user is not null,
            ActivePublicationCount = user is null ? 0 : await db.Publications.CountAsync(x => x.UserId == user.Id && x.IsActive),
            SharedListCount = user is null ? 0 : await db.SharedPublicationLists.CountAsync(x => x.UserId == user.Id),
            PersonPublicationAmount = await pricingService.GetCurrentPersonPublicationAmountAsync(),
            CompanyMonthlyAmount = await pricingService.GetCurrentCompanyMonthlyAmountAsync(),
            MapStyleUrl = configuration["Map:StyleUrl"] ?? string.Empty,
            MapTilesUrlTemplate = configuration["Map:TilesUrlTemplate"] ?? string.Empty,
            MapAttributionHtml = configuration["Map:AttributionHtml"] ?? string.Empty,
            MapGeocodingSearchUrlTemplate = configuration["Map:GeocodingSearchUrlTemplate"] ?? string.Empty,
            MapReverseGeocodingUrlTemplate = configuration["Map:ReverseGeocodingUrlTemplate"] ?? string.Empty,
            SubmitEndpoint = AppendDebugFlag("/api/content/create", IsDebugModeRequested() || user?.IsDebugUser == true),
            OperationOptions = []
        };

        return PartialView("~/Views/Content/Create.cshtml", model);
    }

    [HttpGet("express")]
    public IActionResult Express() => PartialView("~/Views/Content/Express.cshtml");

    [HttpPost("express/analyze")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AnalyzeExpress([FromBody] ExpressAnalyzeRequest request, [FromServices] GeminiExpressPublicationService expressAi, CancellationToken cancellationToken)
    {
        if (!currentUserAccessor.IsAuthenticated || currentUserAccessor.UserId is not int userId)
            return Unauthorized(new { message = "Tenés que iniciar sesión para usar Publicación Express." });
        try
        {
            var result = await expressAi.AnalyzeAsync(userId, request.Description, request.ImageUrls, request.VideoUrl, cancellationToken);
            return Ok(new { proposal = result.Proposal });
        }
        catch (ExpressAiException ex)
        {
            return StatusCode(ex.StatusCode, new { message = ex.Message });
        }
    }

    [HttpPost("express/transcribe")]
    [ValidateAntiForgeryToken]
    [RequestFormLimits(MultipartBodyLengthLimit = 6 * 1024 * 1024)]
    [RequestSizeLimit(6 * 1024 * 1024)]
    public async Task<IActionResult> TranscribeExpress([FromForm] IFormFile? audio, [FromServices] GeminiExpressPublicationService expressAi, CancellationToken cancellationToken)
    {
        if (!currentUserAccessor.IsAuthenticated)
            return Unauthorized(new { message = "Tenés que iniciar sesión para usar el dictado." });
        if (audio is null)
            return BadRequest(new { message = "No recibimos el audio a transcribir." });

        try
        {
            await using var stream = audio.OpenReadStream();
            var transcript = await expressAi.TranscribeAsync(stream, audio.ContentType, audio.Length, cancellationToken);
            return Ok(new { text = transcript });
        }
        catch (ExpressAiException ex)
        {
            return StatusCode(ex.StatusCode, new { message = ex.Message });
        }
    }

    [HttpGet("edit/{id:int}")]
    public async Task<IActionResult> Edit(int id)
    {
        if (!currentUserAccessor.IsAuthenticated || currentUserAccessor.UserId is not int userId)
        {
            return Unauthorized();
        }

        var user = await LoadCurrentUserAsync();
        if (user is null)
        {
            return Unauthorized();
        }

        var publication = await publicationService.GetOwnedByIdAsync(id, userId);
        if (publication is null)
        {
            return NotFound();
        }

        var categories = await publicationCategoryService.GetActiveByGroupAsync(publication.Group);
        var input = new PublicationCreateRequest
        {
            Group = publication.Group,
            CategoryId = publication.CategoryId,
            Title = publication.Title,
            Price = publication.Price,
            Currency = publication.Currency,
            Locality = publication.Locality,
            ShortDescription = publication.ShortDescription,
            LongDescription = publication.LongDescription,
            ImagesCsv = string.Join(",", publication.ImageList),
            VideoUrl = publication.PrimaryVideoUrl,
            PrimaryMediaType = publication.IsVideoPrimary ? "video" : "image",
            ContactName = publication.ContactName,
            ContactPhone = publication.ContactPhone,
            ContactEmail = publication.ContactEmail,
            Operation = publication.OperationType?.ToDisplayName(),
            Featured = publication.Featured,
            InternalNotes = publication.InternalNotes,
            Latitude = publication.Latitude,
            Longitude = publication.Longitude,
            NoLocation = publication.HideFromMap,
            DynamicFields = publication.FieldValues
                .Where(x => !string.Equals(x.CategoryField?.InternalName, "operacion", StringComparison.OrdinalIgnoreCase))
                .Select(x => new PublicationDynamicFieldInput
                {
                    FieldId = x.CategoryFieldId,
                    ValueText = x.ValueText,
                    ValueNumber = x.ValueNumber,
                    ValueBoolean = x.ValueBoolean
                })
                .ToList()
        };

        var hasTechnicalValues = publication.FieldValues.Any(x =>
            x.CategoryField is not null
            && !string.Equals(x.CategoryField.InternalName, "operacion", StringComparison.OrdinalIgnoreCase)
            && !(x.CategoryField.ShowInBasicData || x.CategoryField.Required)
            && (x.ValueBoolean.HasValue || x.ValueNumber.HasValue || !string.IsNullOrWhiteSpace(x.ValueText)));

        var model = new CreatePublicationContentViewModel
        {
            Input = input,
            GroupOptions = await publicationGroupTypeService.GetActiveAsync(),
            Categories = categories,
            IsAuthenticated = true,
            RequiresLogin = false,
            CurrentUserName = user.Name,
            CurrentUserEmail = user.Email,
            CurrentUserPhone = user.Phone,
            SuggestedLocalityLabel = string.IsNullOrWhiteSpace(publication.Locality) ? null : publication.Locality,
            SuggestedMapLatitude = publication.HideFromMap
                ? user.ArgentineLocality?.Latitude
                : publication.Latitude ?? user.ArgentineLocality?.Latitude,
            SuggestedMapLongitude = publication.HideFromMap
                ? user.ArgentineLocality?.Longitude
                : publication.Longitude ?? user.ArgentineLocality?.Longitude,
            IsPaidSiteEnabled = await parameters.GetBoolAsync(VentaMapParameterService.PaidSiteEnabled, fallback: false),
            IsCompanyAccount = user.IsCompany,
            IsBillingExempt = user.IsBillingExempt == 1,
            IsBillingForced = user.IsBillingExempt == 2,
            // A pending ad can be upgraded to the complete format while it is
            // being edited. Show the same live price calculation as Create so
            // the owner knows what will be charged before paying.
            ShowPublicationChargeEstimator = publication.Status == PublicationStatus.PendingPayment,
            ActivePublicationCount = await db.Publications.CountAsync(x => x.UserId == user.Id && x.IsActive),
            PersonPublicationAmount = await pricingService.GetCurrentPersonPublicationAmountAsync(),
            CompanyMonthlyAmount = await pricingService.GetCurrentCompanyMonthlyAmountAsync(),
            MapStyleUrl = configuration["Map:StyleUrl"] ?? string.Empty,
            MapTilesUrlTemplate = configuration["Map:TilesUrlTemplate"] ?? string.Empty,
            MapAttributionHtml = configuration["Map:AttributionHtml"] ?? string.Empty,
            MapGeocodingSearchUrlTemplate = configuration["Map:GeocodingSearchUrlTemplate"] ?? string.Empty,
            MapReverseGeocodingUrlTemplate = configuration["Map:ReverseGeocodingUrlTemplate"] ?? string.Empty,
            FormEyebrow = "Mis anuncios",
            FormTitle = "Editar anuncio",
            FormDescription = "Modifica los mismos datos que usas al crear un anuncio, incluyendo imagenes, video, ubicacion y ficha tecnica.",
            SubmitButtonText = "Guardar cambios",
            CancelUrl = "/MisAnuncios",
            SubmitEndpoint = AppendDebugFlag($"/api/content/edit/{publication.Id}", IsDebugModeRequested() || user.IsDebugUser),
            ShowLocationSection = !publication.HideFromMap,
            ShowTechnicalSection = hasTechnicalValues,
            OperationOptions = await GetOperationOptionsForCategoryAsync(publication.CategoryId),
            InitialDynamicFieldValues = publication.FieldValues
                .Where(x => !string.Equals(x.CategoryField?.InternalName, "operacion", StringComparison.OrdinalIgnoreCase))
                .Select(x => new CreatePublicationDynamicFieldValueSeed
                {
                    InternalName = x.CategoryField?.InternalName ?? string.Empty,
                    Value = x.ValueBoolean.HasValue
                        ? x.ValueBoolean.Value.ToString().ToLowerInvariant()
                        : x.ValueNumber?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? x.ValueText ?? string.Empty
                })
                .Where(x => !string.IsNullOrWhiteSpace(x.InternalName))
                .ToList()
        };

        return PartialView("~/Views/Content/Create.cshtml", model);
    }

    [HttpGet("categories")]
    public async Task<IActionResult> Categories([FromQuery] string? group = null)
    {
        var selectedGroup = ParseGroupFilter(group) ?? PublicationGroup.Inmuebles;
        var categories = await publicationCategoryService.GetActiveByGroupAsync(selectedGroup);

        return Ok(categories.Select(x => new
        {
            id = x.Id,
            name = x.Name
        }));
    }

    [HttpGet("required-filter-fields")]
    public async Task<IActionResult> RequiredFilterFields([FromQuery] string? group = null)
    {
        var selectedGroup = ParseGroupFilter(group);
        var fields = await GetRequiredFieldsForSearchGroupAsync(selectedGroup);
        return Ok(fields.Select(x => new
        {
            id = x.Id,
            label = x.Label,
            internalName = x.InternalName,
            dataType = SplitCsvOptions(x.OptionsCsv).Length > 0
                ? PublicationCategoryFieldDataType.Lista.ToString().ToLowerInvariant()
                : x.DataType.ToString().ToLowerInvariant(),
            required = x.Required,
            options = SplitCsvOptions(x.OptionsCsv)
        }));
    }

    [HttpPost("report")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Report([FromBody] ReportPublicationRequest request)
    {
        if (currentUserAccessor.UserId is not int userId)
        {
            return Unauthorized(new { message = "Debes iniciar sesión para denunciar un anuncio." });
        }

        if (!ModelState.IsValid)
        {
            return BadRequest(new { message = "Datos invalidos para la denuncia." });
        }

        var reasonExists = await db.PublicationReportReasons.AnyAsync(x => x.Id == request.ReasonId && x.IsActive);
        if (!reasonExists)
        {
            return BadRequest(new { message = "Selecciona un motivo de denuncia valido." });
        }

        var result = await reportService.CreateAsync(request.PublicationId, userId, request.ReasonId, request.Comment);
        if (!result.Success)
        {
            return StatusCode(result.StatusCode, new { message = result.Message });
        }

        return Ok(new { message = result.Message });
    }

    [HttpGet("owner-media/{publicationId:int}")]
    public async Task<IActionResult> OwnerMedia(int publicationId, CancellationToken cancellationToken)
    {
        if (!currentUserAccessor.IsAuthenticated || currentUserAccessor.UserId is not int userId)
        {
            return Unauthorized();
        }

        var imageUrl = await db.Publications
            .AsNoTracking()
            .Where(x => x.Id == publicationId && x.UserId == userId)
            .SelectMany(x => x.MediaItems
                .Where(media => media.MediaType == PublicationMediaType.Image && !string.IsNullOrWhiteSpace(media.Url))
                .OrderByDescending(media => media.IsPrimary)
                .ThenBy(media => media.SortOrder)
                .Select(media => media.Url))
            .FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(imageUrl))
        {
            return NotFound();
        }

        var file = await imageStorageService.GetManagedPublicObjectAsync(imageUrl, cancellationToken);
        if (file is not null) return File(file.Value.Content, file.Value.ContentType);
        return Redirect(imageUrl);
    }

    [HttpPost("create")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> CreatePost([FromBody] CreatePublicationApiRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(new
            {
                message = "Revisa los datos del formulario.",
                errors = ModelStateToFieldErrors(ModelState)
            });
        }

        if (!currentUserAccessor.IsAuthenticated || currentUserAccessor.UserId is not int userId)
        {
            return Unauthorized(new { message = "Tenes que iniciar sesion para publicar." });
        }

        var user = await db.Users
            .Include(x => x.ArgentineLocality)
            .FirstOrDefaultAsync(x => x.Id == userId);
        if (user is null)
        {
            return Unauthorized(new { message = "No se encontro el usuario autenticado." });
        }

        if (!user.CanPublish)
        {
            return StatusCode(403, new { message = "No puedes publicar nuevos anuncios hasta que un administrador revise el anuncio denunciado." });
        }

        if (await billingService.IsPublishingBlockedAsync(user))
        {
            return StatusCode(403, new
            {
                message = "Tenés un pago mensual pendiente vencido. Regularizalo desde Pagos mensuales para dar de alta nuevos anuncios.",
                billingUrl = "/Account/Billing"
            });
        }

        if (await billingService.HasReachedCompanyPublicationLimitAsync(user))
        {
            return StatusCode(403, new { message = "Tu cuenta empresa ya tiene 50 anuncios activos simultáneos. Da de baja uno para publicar otro." });
        }

        request.Currency = NormalizeCurrency(request.Currency);
        if (request.NoLocation)
        {
            request.Locality = request.Locality.Trim();
            if (string.IsNullOrWhiteSpace(request.Locality))
            {
                request.Locality = user.ArgentineLocality?.Locality?.Trim() ?? string.Empty;
            }
            if (!request.Latitude.HasValue)
            {
                request.Latitude = user.ArgentineLocality?.Latitude;
            }
            if (!request.Longitude.HasValue)
            {
                request.Longitude = user.ArgentineLocality?.Longitude;
            }
            request.Address = null;
        }
        request.ContactName = user.Name;
        request.ContactPhone = user.Phone;
        request.ContactEmail = user.Email;
        request.PublisherMode = "Account";
        request.VideoUrl = string.IsNullOrWhiteSpace(request.VideoUrl) ? null : request.VideoUrl.Trim();
        request.PrimaryMediaType = NormalizePrimaryMediaType(request.PrimaryMediaType);
        if (request.VideoUrl is null) request.PrimaryMediaType = "video";

        var category = await publicationCategoryService.GetActiveByIdAsync(request.CategoryId);
        request.Title = BuildPublicationTitle(category?.Name, request.Locality, request.Latitude, request.Longitude, request.NoLocation);

        var errors = await ValidateCreateRequestAsync(request, user.IsCompany ? 30 : 10);
        if (errors.Count > 0)
        {
            logger.LogWarning("CreatePublication rejected by business validation for user {UserId}. Errors: {@Errors}", user.Id, errors);
            return BadRequest(new { message = "Revisa los datos del formulario.", errors });
        }

        var needsPersonPack = await billingService.IsPersonPublicationPackRequiredAsync(user, request);
        var creationDevice = GetPublicationCreationDevice(Request.Headers.UserAgent.ToString());
        if (needsPersonPack)
        {
            var pendingResult = await publicationService.CreateAsync(request, user.Id, PublicationStatus.PendingPayment, creationDevice);
            var charge = await billingService.RequirePersonPublicationPackAsync(user, request, pendingResult.Publication.Id);
            if (charge is not null)
            {
                var amountText = PricingService.FormatAmount(await pricingService.GetCurrentPersonPublicationAmountAsync());
                logger.LogInformation(
                    "Publication {PublicationId} for user {UserId} is pending payment; billing charge {ChargeId} was created or reused.",
                    pendingResult.Publication.Id,
                    user.Id,
                    charge.Id);

                return StatusCode(402, new
                {
                    message = $"Este anuncio requiere el anuncio completo de {amountText}. Podés pagarlo desde Mis anuncios.",
                    billingUrl = "/MisAnuncios?status=pending",
                    chargeId = charge.Id
                });
            }

            await publicationService.ActivatePendingPaymentAsync(pendingResult.Publication.Id, user.Id);
            await billingService.ConsumePaidPersonPublicationPackAsync(user.Id);
            return Ok(new
            {
                message = "Anuncio creado.",
                redirectUrl = BuildPublicationDetailsUrl(pendingResult.Publication.Id, IsDebugModeRequested() || user.IsDebugUser)
            });
        }

        (Publication Publication, string? AnonymousPassword) result;
        try
        {
            result = await publicationService.CreateAsync(request, user.Id, PublicationStatus.Active, creationDevice);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "CreatePublication failed while persisting for user {UserId}, category {CategoryId}.", user.Id, request.CategoryId);
            return StatusCode(500, new { message = "No se pudo guardar el anuncio. Intentá nuevamente." });
        }

        return Ok(new
        {
            message = "Anuncio creado.",
            redirectUrl = BuildPublicationDetailsUrl(result.Publication.Id, IsDebugModeRequested() || user.IsDebugUser),
            shareTitle = result.Publication.Title
        });
    }

    [HttpPost("edit/{id:int}")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> EditPost(int id, [FromBody] CreatePublicationApiRequest request)
    {
        if (!ModelState.IsValid)
        {
            return BadRequest(new
            {
                message = "Revisa los datos del formulario.",
                errors = ModelStateToFieldErrors(ModelState)
            });
        }

        if (!currentUserAccessor.IsAuthenticated || currentUserAccessor.UserId is not int userId)
        {
            return Unauthorized(new { message = "Tenes que iniciar sesion para editar." });
        }

        var user = await db.Users
            .Include(x => x.ArgentineLocality)
            .FirstOrDefaultAsync(x => x.Id == userId);
        if (user is null)
        {
            return Unauthorized(new { message = "No se encontro el usuario autenticado." });
        }

        var publication = await publicationService.GetOwnedByIdAsync(id, userId);
        if (publication is null)
        {
            return NotFound(new { message = "El anuncio no existe o no te pertenece." });
        }

        request.Currency = NormalizeCurrency(request.Currency);
        if (request.NoLocation)
        {
            request.Locality = request.Locality.Trim();
            if (string.IsNullOrWhiteSpace(request.Locality))
            {
                request.Locality = user.ArgentineLocality?.Locality?.Trim() ?? string.Empty;
            }
            if (!request.Latitude.HasValue)
            {
                request.Latitude = user.ArgentineLocality?.Latitude;
            }
            if (!request.Longitude.HasValue)
            {
                request.Longitude = user.ArgentineLocality?.Longitude;
            }
            request.Address = null;
        }

        request.ContactName = user.Name;
        request.ContactPhone = user.Phone;
        request.ContactEmail = user.Email;
        request.PublisherMode = "Account";
        request.VideoUrl = string.IsNullOrWhiteSpace(request.VideoUrl) ? null : request.VideoUrl.Trim();
        request.PrimaryMediaType = NormalizePrimaryMediaType(request.PrimaryMediaType);
        if (request.VideoUrl is null) request.PrimaryMediaType = "video";

        var category = await publicationCategoryService.GetActiveByIdAsync(request.CategoryId);
        request.Title = BuildPublicationTitle(category?.Name, request.Locality, request.Latitude, request.Longitude, request.NoLocation);

        var errors = await ValidateCreateRequestAsync(request, user.IsCompany ? 30 : 10);
        if (errors.Count > 0)
        {
            return BadRequest(new { message = "Revisa los datos del formulario.", errors });
        }

        var updated = await publicationService.UpdateOwnedAsync(id, userId, request);
        if (!updated)
        {
            return BadRequest(new { message = "No se pudo actualizar el anuncio." });
        }

        return Ok(new
        {
            message = "Anuncio actualizado.",
            redirectUrl = "/MisAnuncios",
            completionUrl = "/MisAnuncios"
        });
    }

    [HttpPost("upload-images")]
    [IgnoreAntiforgeryToken]
    [RequestFormLimits(MultipartBodyLengthLimit = 100 * 1024 * 1024)]
    [RequestSizeLimit(100 * 1024 * 1024)]
    public async Task<IActionResult> UploadImages([FromForm] List<IFormFile> files)
    {
        if (!currentUserAccessor.IsAuthenticated)
        {
            return Unauthorized(new { message = "Tenes que iniciar sesion para subir imagenes." });
        }

        if (files is null || files.Count == 0)
        {
            logger.LogWarning("UploadImages rejected: no files bound for user {UserId}.", currentUserAccessor.UserId);
            return BadRequest(new { message = "Subi al menos una imagen." });
        }

        var isCompany = currentUserAccessor.UserId is int userId && await db.Users
            .Where(user => user.Id == userId)
            .Select(user => user.IsCompany)
            .FirstOrDefaultAsync();
        var maxImages = isCompany ? 30 : 10;
        if (files.Count > maxImages)
        {
            logger.LogWarning("UploadImages rejected: too many files ({Count}) for user {UserId}.", files.Count, currentUserAccessor.UserId);
            return BadRequest(new { message = $"Podes subir hasta {maxImages} imagenes." });
        }

        var fileInfo = files.Select(file => new { file.FileName, file.Length, file.ContentType }).ToList();
        logger.LogInformation("UploadImages received {Count} files for user {UserId}: {@Files}.", files.Count, currentUserAccessor.UserId, fileInfo);

        try
        {
            var urls = await imageStorageService.UploadPublicationImagesAsync(files, maxImages);
            if (urls.Count == 0)
            {
                logger.LogWarning("UploadImages produced no urls for user {UserId}. File info: {@Files}.", currentUserAccessor.UserId, fileInfo);
                return BadRequest(new { message = "No se pudieron guardar imagenes validas." });
            }

            return Ok(new { urls });
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "UploadImages configuration/validation failure for user {UserId}. File info: {@Files}.", currentUserAccessor.UserId, fileInfo);
            return BadRequest(new { message = ex.Message });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "UploadImages unexpected failure for user {UserId}. File info: {@Files}.", currentUserAccessor.UserId, fileInfo);
            return StatusCode(500, new { message = ex.Message });
        }
    }

    [HttpPost("upload-video")]
    [IgnoreAntiforgeryToken]
    [RequestFormLimits(MultipartBodyLengthLimit = 160 * 1024 * 1024)]
    [RequestSizeLimit(160 * 1024 * 1024)]
    public async Task<IActionResult> UploadVideo([FromForm] IFormFile? file, CancellationToken cancellationToken)
    {
        if (!currentUserAccessor.IsAuthenticated)
        {
            return Unauthorized(new { message = "Tenes que iniciar sesion para subir videos." });
        }

        if (file is null || file.Length <= 0)
        {
            videoUploadLogger.LogWarning("Proxy video upload rejected for user {UserId}: no valid file was received.", currentUserAccessor.UserId);
            return BadRequest(new { message = "Subi un video valido." });
        }

        var fileInfo = new { file.FileName, file.Length, file.ContentType };
        logger.LogInformation("UploadVideo received file for user {UserId}: {@File}.", currentUserAccessor.UserId, fileInfo);
        videoUploadLogger.LogInformation("Proxy video upload received for user {UserId}: {@File}.", currentUserAccessor.UserId, fileInfo);

        try
        {
            var url = await imageStorageService.UploadPendingPublicationVideoAsync(file, cancellationToken);
            videoUploadLogger.LogInformation("Proxy video upload stored as pending for server processing. User {UserId}, file {@File}.", currentUserAccessor.UserId, fileInfo);
            return Ok(new { url, processOnServer = true });
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "UploadVideo validation failure for user {UserId}. File info: {@File}.", currentUserAccessor.UserId, fileInfo);
            videoUploadLogger.LogWarning(ex, "Proxy video upload rejected for user {UserId}. File info: {@File}.", currentUserAccessor.UserId, fileInfo);
            return BadRequest(new { message = ex.Message });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "UploadVideo unexpected failure for user {UserId}. File info: {@File}.", currentUserAccessor.UserId, fileInfo);
            videoUploadLogger.LogError(ex, "Proxy video upload failed for user {UserId}. File info: {@File}.", currentUserAccessor.UserId, fileInfo);
            return StatusCode(500, new { message = ex.Message });
        }
    }

    [HttpPost("prepare-direct-video-upload")]
    [IgnoreAntiforgeryToken]
    public IActionResult PrepareDirectVideoUpload([FromBody] DirectVideoUploadRequest request)
    {
        if (!currentUserAccessor.IsAuthenticated)
        {
            return Unauthorized(new { message = "Tenes que iniciar sesion para subir videos." });
        }

        try
        {
            var upload = imageStorageService.CreateDirectPublicationVideoUpload(request.FileName, request.ContentType, request.ContentLength, request.ProcessOnServer);
            logger.LogInformation("Prepared direct R2 video upload for user {UserId}. File {FileName}, {Length} bytes.", currentUserAccessor.UserId, request.FileName, request.ContentLength);
            videoUploadLogger.LogInformation("Prepared direct upload for user {UserId}. File {FileName}, content type {ContentType}, {Length} bytes.", currentUserAccessor.UserId, request.FileName, request.ContentType, request.ContentLength);
            return Ok(new { uploadUrl = upload.UploadUrl, publicUrl = upload.PublicUrl, contentType = upload.ContentType, contentLength = upload.ContentLength, processOnServer = upload.ProcessOnServer });
        }
        catch (InvalidOperationException ex)
        {
            videoUploadLogger.LogWarning(ex, "Direct upload preparation rejected for user {UserId}. File {FileName}, content type {ContentType}, {Length} bytes.", currentUserAccessor.UserId, request.FileName, request.ContentType, request.ContentLength);
            return BadRequest(new { message = ex.Message });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not prepare direct R2 video upload for user {UserId}.", currentUserAccessor.UserId);
            videoUploadLogger.LogError(ex, "Direct upload preparation failed for user {UserId}. File {FileName}, content type {ContentType}, {Length} bytes.", currentUserAccessor.UserId, request.FileName, request.ContentType, request.ContentLength);
            return StatusCode(500, new { message = "No se pudo preparar la subida del video." });
        }
    }

    [HttpPost("confirm-direct-video-upload")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> ConfirmDirectVideoUpload([FromBody] ConfirmDirectVideoUploadRequest request, CancellationToken cancellationToken)
    {
        if (!currentUserAccessor.IsAuthenticated)
        {
            return Unauthorized(new { message = "Tenes que iniciar sesion para subir videos." });
        }

        try
        {
            var url = await imageStorageService.ConfirmDirectPublicationVideoUploadAsync(request.PublicUrl, request.ContentLength, request.ContentType, cancellationToken);
            logger.LogInformation("Confirmed direct R2 video upload for user {UserId}: {Url}", currentUserAccessor.UserId, url);
            videoUploadLogger.LogInformation("Confirmed direct upload for user {UserId}. Content type {ContentType}, {Length} bytes.", currentUserAccessor.UserId, request.ContentType, request.ContentLength);
            return Ok(new { url });
        }
        catch (InvalidOperationException ex)
        {
            videoUploadLogger.LogWarning(
                ex,
                "Direct upload confirmation rejected for user {UserId}. Expected {ExpectedLength} bytes, R2 size {R2ActualLength} bytes, expected content type {ExpectedContentType}, R2 content type {R2ContentType}, ETag {R2ETag}, attempts {ConfirmationAttempts}, browser {UserAgent}.",
                currentUserAccessor.UserId,
                request.ContentLength,
                ex.Data["R2ActualLength"] ?? "not available",
                request.ContentType,
                ex.Data["R2ContentType"] ?? "not available",
                ex.Data["R2ETag"] ?? "not available",
                ex.Data["ConfirmationAttempts"] ?? 1,
                Request.Headers.UserAgent.ToString());
            return BadRequest(new { message = ex.Message });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not confirm direct R2 video upload for user {UserId}.", currentUserAccessor.UserId);
            videoUploadLogger.LogError(ex, "Direct upload confirmation failed for user {UserId}. Content type {ContentType}, {Length} bytes.", currentUserAccessor.UserId, request.ContentType, request.ContentLength);
            return StatusCode(500, new { message = "No se pudo confirmar la subida del video." });
        }
    }

    [HttpPost("report-video-upload-failure")]
    [IgnoreAntiforgeryToken]
    public IActionResult ReportVideoUploadFailure([FromBody] VideoUploadFailureReport request)
    {
        if (!currentUserAccessor.IsAuthenticated)
        {
            return Unauthorized();
        }

        videoUploadLogger.LogWarning(
            "Browser video upload failed for user {UserId}. Stage {Stage}, status {StatusCode}, file {FileName}, content type {ContentType}, {Length} bytes, browser {UserAgent}. Message: {Message}",
            currentUserAccessor.UserId,
            NormalizeVideoUploadLogValue(request.Stage, 32),
            request.StatusCode,
            NormalizeVideoUploadLogValue(request.FileName, 255),
            NormalizeVideoUploadLogValue(request.ContentType, 100),
            request.ContentLength,
            NormalizeVideoUploadLogValue(Request.Headers.UserAgent.ToString(), 500),
            NormalizeVideoUploadLogValue(request.Message, 500));

        return NoContent();
    }

    [HttpPost("delete-uploaded-media")]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> DeleteUploadedMedia([FromBody] DeleteUploadedMediaRequest request)
    {
        if (!currentUserAccessor.IsAuthenticated)
        {
            return Unauthorized(new { message = "Tenes que iniciar sesion para borrar archivos subidos." });
        }

        var urls = request.Urls
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Select(url => url.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();

        if (urls.Count == 0)
        {
            return BadRequest(new { message = "No se recibieron archivos para borrar." });
        }

        try
        {
            await imageStorageService.DeletePublicObjectsAsync(urls);
            return Ok(new { deleted = urls.Count });
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "DeleteUploadedMedia validation failure for user {UserId}.", currentUserAccessor.UserId);
            return BadRequest(new { message = ex.Message });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "DeleteUploadedMedia unexpected failure for user {UserId}.", currentUserAccessor.UserId);
            return StatusCode(500, new { message = "No se pudieron borrar los archivos subidos." });
        }
    }

    private async Task<ApplicationUser?> LoadCurrentUserAsync()
    {
        if (!currentUserAccessor.IsAuthenticated || currentUserAccessor.UserId is not int userId)
        {
            return null;
        }

        return await db.Users
            .Include(x => x.ArgentineLocality)
            .FirstOrDefaultAsync(x => x.Id == userId);
    }

    private string? GetOrCreateAnonymousViewerFingerprint()
    {
        var existingValue = Request.Cookies[AnonymousViewerCookieName]?.Trim();
        if (!string.IsNullOrWhiteSpace(existingValue))
        {
            return existingValue[..Math.Min(existingValue.Length, 64)];
        }

        if (currentUserAccessor.IsAuthenticated)
        {
            return null;
        }

        var newValue = Guid.NewGuid().ToString("N");
        Response.Cookies.Append(AnonymousViewerCookieName, newValue, new CookieOptions
        {
            HttpOnly = true,
            IsEssential = true,
            SameSite = SameSiteMode.Lax,
            Secure = Request.IsHttps,
            Expires = DateTimeOffset.UtcNow.AddYears(2)
        });

        return newValue;
    }

    private static PublicationCreationDevice GetPublicationCreationDevice(string? userAgent)
    {
        var value = userAgent ?? string.Empty;
        var deviceType = value.Contains("iPad", StringComparison.OrdinalIgnoreCase)
            || value.Contains("Tablet", StringComparison.OrdinalIgnoreCase)
            ? "Tablet"
            : value.Contains("Mobi", StringComparison.OrdinalIgnoreCase)
                || value.Contains("Android", StringComparison.OrdinalIgnoreCase)
                || value.Contains("iPhone", StringComparison.OrdinalIgnoreCase)
                ? "Mobile"
                : string.IsNullOrWhiteSpace(value) ? "Unknown" : "Desktop";

        var operatingSystem = value.Contains("Android", StringComparison.OrdinalIgnoreCase) ? "Android"
            : value.Contains("iPhone", StringComparison.OrdinalIgnoreCase) || value.Contains("iPad", StringComparison.OrdinalIgnoreCase) ? "iOS"
            : value.Contains("Windows", StringComparison.OrdinalIgnoreCase) ? "Windows"
            : value.Contains("Mac OS", StringComparison.OrdinalIgnoreCase) ? "macOS"
            : value.Contains("Linux", StringComparison.OrdinalIgnoreCase) ? "Linux"
            : null;

        var browser = value.Contains("Edg/", StringComparison.OrdinalIgnoreCase) ? "Edge"
            : value.Contains("OPR/", StringComparison.OrdinalIgnoreCase) ? "Opera"
            : value.Contains("Firefox/", StringComparison.OrdinalIgnoreCase) ? "Firefox"
            : value.Contains("Chrome/", StringComparison.OrdinalIgnoreCase) ? "Chrome"
            : value.Contains("Safari/", StringComparison.OrdinalIgnoreCase) ? "Safari"
            : null;

        return new PublicationCreationDevice
        {
            DeviceType = deviceType,
            OperatingSystem = operatingSystem,
            Browser = browser
        };
    }

    private async Task<List<object>> ValidateCreateRequestAsync(CreatePublicationApiRequest request, int maxImages)
    {
        var errors = new List<object>();

        void AddError(string field, string message)
        {
            errors.Add(new { field, message });
        }

        if (!await publicationGroupTypeService.ExistsAsync(request.Group)) AddError("group", "Selecciona el tipo de anuncio.");

        var categoryExists = false;
        if (request.CategoryId <= 0)
        {
            AddError("category", "Selecciona una categoria.");
        }
        else
        {
            categoryExists = await publicationCategoryService.ExistsAsync(request.Group, request.CategoryId);
            if (!categoryExists)
            {
                AddError("category", "La categoria no corresponde al tipo elegido.");
            }
        }

        if (categoryExists)
        {
            foreach (var dynamicError in await publicationService.ValidateDynamicFieldsAsync(request))
            {
                errors.Add(dynamicError);
            }
        }

        if (request.Price <= 0) AddError("price", "Ingresa un precio mayor a cero.");
        if (request.Group is PublicationGroup.Inmuebles or PublicationGroup.Rodados or PublicationGroup.Embarcaciones
            && decimal.Truncate(request.Price) != request.Price)
        {
            AddError("price", "El precio debe ser un número entero, sin decimales.");
        }
        if (string.IsNullOrWhiteSpace(request.Currency)) AddError("currency", "Selecciona la moneda.");
        if (request.NoLocation && string.IsNullOrWhiteSpace(request.Locality)) AddError("locationSearch", "Completa tu localidad de usuario o marca un punto en el mapa.");
        if (!request.NoLocation && string.IsNullOrWhiteSpace(request.Locality)) AddError("locationSearch", "Indica la ubicacion del anuncio.");
        if (!request.NoLocation && (request.Latitude is null || request.Longitude is null))
        {
            AddError("locationSearch", "Marca un punto valido en el mapa.");
        }

        if (string.IsNullOrWhiteSpace(request.ShortDescription)) AddError("shortDescription", "Completa la descripcion corta.");
        if (request.ShortDescription?.Length > 60) AddError("shortDescription", "La descripción corta debe tener como máximo 60 caracteres, incluidos los espacios.");
        if (string.IsNullOrWhiteSpace(request.LongDescription)) AddError("longDescription", "Completa la descripcion completa.");
        if (ContainsHyperlink(request.ShortDescription)) AddError("shortDescription", "No se permiten hipervinculos en la descripcion.");
        if (ContainsHyperlink(request.LongDescription)) AddError("longDescription", "No se permiten hipervinculos en la descripcion.");
        if (string.IsNullOrWhiteSpace(request.ImagesCsv)) AddError("imagesCsv", "Subi al menos una imagen.");
        if (request.ImagesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length > maxImages)
        {
            AddError("imagesCsv", $"Podes subir hasta {maxImages} imagenes.");
        }
        if (!string.IsNullOrWhiteSpace(request.VideoUrl)
            && !Uri.IsWellFormedUriString(request.VideoUrl, UriKind.Absolute)
            && !request.VideoUrl.StartsWith("/", StringComparison.Ordinal))
        {
            AddError("videoUrl", "El video principal no tiene una URL valida.");
        }

        return errors;
    }

    private static bool ContainsHyperlink(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return HyperlinkPattern().IsMatch(value);
    }

    [GeneratedRegex(
        @"(?ix)(https?://|ftp://|mailto:|www\.|\b[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.(?:com\.ar|net\.ar|org\.ar|com|net|org|info|io|app|co|uy|py|br|cl|es|dev|site|online|store|shop|me|ly)\b)",
        RegexOptions.CultureInvariant)]
    private static partial Regex HyperlinkPattern();

    private static List<object> ModelStateToFieldErrors(ModelStateDictionary modelState)
    {
        var errors = new List<object>();

        foreach (var entry in modelState)
        {
            if (entry.Value?.Errors.Count is not > 0)
            {
                continue;
            }

            var field = NormalizeModelStateFieldName(entry.Key);
            if (string.IsNullOrWhiteSpace(field))
            {
                continue;
            }

            foreach (var error in entry.Value.Errors)
            {
                var message = string.IsNullOrWhiteSpace(error.ErrorMessage) ? "Campo inválido." : error.ErrorMessage;
                errors.Add(new { field, message });
            }
        }

        return errors;
    }

    private static string NormalizeVideoUploadLogValue(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "(no informado)";
        }

        var normalized = value.Trim().Replace('\r', ' ').Replace('\n', ' ');
        return normalized.Length <= maxLength ? normalized : normalized[..maxLength];
    }

    private static string NormalizeModelStateFieldName(string field)
    {
        var raw = field.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        if (raw.StartsWith("$."))
        {
            raw = raw[2..];
        }

        if (raw.Contains('.'))
        {
            raw = raw[(raw.LastIndexOf('.') + 1)..];
        }

        return raw switch
        {
            "Group" => "group",
            "CategoryId" => "category",
            "Category" => "category",
            "Price" => "price",
            "Operation" => "operation",
            "Currency" => "currency",
            "Locality" => "locationSearch",
            "Latitude" => "locationSearch",
            "Longitude" => "locationSearch",
            "ShortDescription" => "shortDescription",
            "LongDescription" => "longDescription",
            "ImagesCsv" => "imagesCsv",
            "VideoUrl" => "videoUrl",
            _ when raw.Length == 1 => raw.ToLowerInvariant(),
            _ => char.ToLowerInvariant(raw[0]) + raw[1..]
        };
    }

    private static string NormalizeCurrency(string? currency)
    {
        var normalized = string.IsNullOrWhiteSpace(currency)
            ? string.Empty
            : currency.Trim().ToUpperInvariant();

        return normalized switch
        {
            "ARS" or "AR$" => "AR$",
            _ => "U$D"
        };
    }

    private static string NormalizePrimaryMediaType(string? primaryMediaType)
        => string.Equals(primaryMediaType, "image", StringComparison.OrdinalIgnoreCase) ? "image" : "video";

    private static PublicationSearchFilters BuildSearchFilters(decimal? priceFrom, decimal? priceTo, IQueryCollection query)
    {
        var filters = new PublicationSearchFilters
        {
            Operation = string.IsNullOrWhiteSpace(query["operation"])
                ? null
                : query["operation"].ToString().Trim(),
            CategoryId = int.TryParse(query["categoryId"], out var categoryId) && categoryId > 0 ? categoryId : null,
            PriceCurrency = query["priceCurrency"] == "ARS" ? "ARS" : query["priceCurrency"] == "USD" ? "USD" : null,
            PriceFrom = priceFrom is >= 0 ? priceFrom : null,
            PriceTo = priceTo is >= 0 ? priceTo : null,
            RadiusKm = NormalizeRadiusKm(query),
            North = double.TryParse(query["north"], NumberStyles.Float, CultureInfo.InvariantCulture, out var north) ? north : null,
            South = double.TryParse(query["south"], NumberStyles.Float, CultureInfo.InvariantCulture, out var south) ? south : null,
            East = double.TryParse(query["east"], NumberStyles.Float, CultureInfo.InvariantCulture, out var east) ? east : null,
            West = double.TryParse(query["west"], NumberStyles.Float, CultureInfo.InvariantCulture, out var west) ? west : null
        };

        var fieldIds = query["filterFieldId"];
        var values = query["filterValue"];
        var count = Math.Max(fieldIds.Count, values.Count);
        for (var i = 0; i < count; i++)
        {
            var rawFieldId = i < fieldIds.Count ? fieldIds[i] : null;
            var rawValue = i < values.Count ? values[i] : null;
            if (!int.TryParse(rawFieldId, out var fieldId) || fieldId <= 0 || string.IsNullOrWhiteSpace(rawValue))
            {
                continue;
            }

            filters.FieldFilters.Add(new PublicationFieldSearchFilter
            {
                FieldId = fieldId,
                Value = rawValue.Trim()
            });
        }

        return filters;
    }

    private static int? NormalizeRadiusKm(IQueryCollection query)
    {
        if (!query.ContainsKey("radioKm"))
        {
            return DefaultSearchRadiusKm;
        }

        return int.TryParse(query["radioKm"], out var radiusKm) && radiusKm > 0
            ? Math.Clamp(radiusKm, 1, 200)
            : null;
    }

    private static bool ShouldLoadExpandedRadiusFallback(PublicationSearchFilters filters, int totalResults)
    {
        return totalResults == 0
            && filters.RadiusKm == DefaultSearchRadiusKm
            && filters.North is null
            && filters.South is null
            && filters.East is null
            && filters.West is null;
    }

    private static PublicationSearchFilters CloneFiltersWithRadius(PublicationSearchFilters filters, int radiusKm)
    {
        return new PublicationSearchFilters
        {
            Operation = filters.Operation,
            CategoryId = filters.CategoryId,
            PriceFrom = filters.PriceFrom,
            PriceTo = filters.PriceTo,
            PriceCurrency = filters.PriceCurrency,
            ExchangeRate = filters.ExchangeRate,
            RadiusKm = radiusKm,
            North = filters.North,
            South = filters.South,
            East = filters.East,
            West = filters.West,
            FieldFilters = filters.FieldFilters
                .Select(x => new PublicationFieldSearchFilter
                {
                    FieldId = x.FieldId,
                    Value = x.Value
                })
                .ToList()
        };
    }

    private static decimal NormalizePriceSliderMax(decimal activeMaxPrice, PublicationSearchFilters filters)
    {
        var effectiveMax = new[]
        {
            activeMaxPrice,
            filters.PriceFrom ?? 0m,
            filters.PriceTo ?? 0m,
            100000m
        }.Max();

        return Math.Ceiling(effectiveMax / 10000m) * 10000m;
    }

    private static string BuildGalleryApiEndpoint(string group, string? query, PublicationSearchFilters filters, bool includeDebug)
    {
        var parts = new List<string>
        {
            $"group={Uri.EscapeDataString(group)}",
            $"query={Uri.EscapeDataString(query ?? string.Empty)}"
        };

        AddFilterQueryParts(parts, filters);
        if (includeDebug)
        {
            parts.Add("debug=1");
        }
        return $"/api/content/gallery-items?{string.Join("&", parts)}";
    }

    private static string BuildMapMarkersApiEndpoint(string group, string? query, PublicationSearchFilters filters, bool includeDebug)
    {
        var parts = new List<string>
        {
            $"group={Uri.EscapeDataString(group)}",
            $"query={Uri.EscapeDataString(query ?? string.Empty)}"
        };

        AddFilterQueryParts(parts, filters);
        if (includeDebug)
        {
            parts.Add("debug=1");
        }

        return $"/api/content/map-markers?{string.Join("&", parts)}";
    }

    private bool IsDebugModeRequested()
    {
        return string.Equals(Request.Query["debug"], "1", StringComparison.Ordinal);
    }

    private async Task<bool> CanViewDebugPublicationsAsync()
    {
        if (IsDebugModeRequested())
        {
            return true;
        }

        return currentUserAccessor.UserId is int userId
            && await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId && x.IsDebugUser);
    }

    private static string AppendDebugFlag(string url, bool includeDebug)
    {
        if (!includeDebug)
        {
            return url;
        }

        return url.Contains('?', StringComparison.Ordinal) ? $"{url}&debug=1" : $"{url}?debug=1";
    }

    private static string BuildPublicationDetailsUrl(int publicationId, bool includeDebug)
    {
        return AppendDebugFlag($"/Publications/Details/{publicationId}", includeDebug);
    }

    private async Task<List<PublicationGroupType>> GetBrowseGroupOptionsAsync()
    {
        var groups = await publicationGroupTypeService.GetActiveAsync();
        if (groups.Any(x => string.Equals(x.Name, "Todos", StringComparison.OrdinalIgnoreCase)))
        {
            return groups;
        }

        return
        [
            new PublicationGroupType
            {
                Id = 0,
                Name = "Todos",
                SortOrder = int.MinValue,
                IsActive = true
            },
            .. groups
        ];
    }

    private async Task<List<PublicationCategoryField>> GetRequiredFieldsForSearchGroupAsync(PublicationGroup? group)
    {
        if (group is not null)
        {
            return await publicationCategoryFieldService.GetRequiredActiveByGroupAsync(group.Value);
        }

        var operationField = await publicationCategoryFieldService.GetOperationFilterForAllGroupsAsync();
        return operationField is null ? [] : [operationField];
    }

    private static void AddFilterQueryParts(List<string> parts, PublicationSearchFilters filters)
    {
        if (filters.CategoryId is int categoryId && categoryId > 0)
        {
            parts.Add($"categoryId={categoryId.ToString(CultureInfo.InvariantCulture)}");
        }

        if (filters.PriceCurrency != null) parts.Add($"priceCurrency={filters.PriceCurrency}");
        if (filters.PriceFrom is decimal priceFrom)
        {
            parts.Add($"priceFrom={Uri.EscapeDataString(priceFrom.ToString(CultureInfo.InvariantCulture))}");
        }

        if (filters.PriceTo is decimal priceTo)
        {
            parts.Add($"priceTo={Uri.EscapeDataString(priceTo.ToString(CultureInfo.InvariantCulture))}");
        }

        if (filters.RadiusKm is int radiusKm && radiusKm > 0)
        {
            parts.Add($"radioKm={radiusKm.ToString(CultureInfo.InvariantCulture)}");
        }

        if (!string.IsNullOrWhiteSpace(filters.Operation))
        {
            parts.Add($"operation={Uri.EscapeDataString(filters.Operation)}");
        }

        foreach (var filter in filters.FieldFilters)
        {
            if (filter.FieldId <= 0 || string.IsNullOrWhiteSpace(filter.Value))
            {
                continue;
            }

            parts.Add($"filterFieldId={filter.FieldId.ToString(CultureInfo.InvariantCulture)}");
            parts.Add($"filterValue={Uri.EscapeDataString(filter.Value)}");
        }
    }

    private static string[] SplitCsvOptions(string? optionsCsv)
    {
        return string.IsNullOrWhiteSpace(optionsCsv)
            ? []
            : optionsCsv.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private async Task<List<string>> GetOperationOptionsForCategoryAsync(int categoryId)
    {
        if (categoryId <= 0)
        {
            return [];
        }

        var fields = await publicationCategoryFieldService.GetActiveByCategoryIdAsync(categoryId);
        return fields
            .Where(x => string.Equals(x.InternalName, "operacion", StringComparison.OrdinalIgnoreCase))
            .SelectMany(x => SplitCsvOptions(x.OptionsCsv))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string BuildPublicationTitle(string? categoryName, string? locality, double? latitude, double? longitude, bool noLocation)
    {
        var category = categoryName?.Trim();
        var city = locality?.Trim();
        var hasSelectedMapLocation = !noLocation && latitude.HasValue && longitude.HasValue;

        if (!string.IsNullOrWhiteSpace(category) && !string.IsNullOrWhiteSpace(city) && hasSelectedMapLocation)
        {
            return $"{category} en {city}";
        }

        return category ?? "Nuevo anuncio";
    }

    private static int NormalizeTextPageSize(int pageSize)
    {
        return pageSize switch
        {
            100 => 100,
            200 => 200,
            _ => 50
        };
    }

    private static string NormalizeBrowseMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "Galeria";
        }

        var normalized = value.Trim().Normalize(NormalizationForm.FormD);
        var buffer = new char[normalized.Length];
        var length = 0;

        foreach (var character in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            buffer[length++] = char.ToLowerInvariant(character);
        }

        var compactValue = new string(buffer, 0, length);
        return compactValue switch
        {
            "mapa" => "Mapa",
            "texto" => "Texto",
            "galeria" => "Galeria",
            _ => "Galeria"
        };
    }

    private static PublicationGroup? ParseGroupFilter(string? value)
    {
        return string.Equals(value?.Trim(), "Todos", StringComparison.OrdinalIgnoreCase)
            ? null
            : PublicationGroupExtensions.ParseOrDefault(value);
    }

    /// <summary>
    /// Limita la cantidad de publicaciones que salen en la vista de mapa.
    ///
    /// Qué resuelve:
    /// - Evita entregar cientos o miles de markers de una sola vez.
    /// - Mantiene más liviana la serialización del JSON del mapa.
    /// - Reduce trabajo de render del navegador y evita que el mapa se vuelva tosco al moverlo.
    ///
    /// Criterio aplicado:
    /// - Solo conserva publicaciones con coordenadas válidas.
    /// - Prioriza destacadas primero.
    /// - Dentro de ese grupo, prioriza las más recientes.
    /// - Finalmente corta en un máximo fijo.
    ///
    /// La idea es que el mapa no intente mostrar "todo", sino una muestra útil y estable.
    /// Si en el futuro se quiere una política mejor, este es el único punto a reemplazar
    /// por lógica de bounding box, zoom, clustering o relevancia geográfica.
    /// </summary>
    private static List<Publication> LimitMapPublications(IEnumerable<Publication> publications, int maxItems)
    {
        return publications
            .Where(x => x.Latitude.HasValue && x.Longitude.HasValue && !x.HideFromMap)
            .OrderByDescending(x => x.Featured)
            .ThenByDescending(x => x.CreatedAtUtc)
            .Take(Math.Max(1, maxItems))
            .ToList();
    }

    private static object MapGalleryItem(Publication item, bool isFavorite, bool includeDebug)
    {
        var images = item.ImageList
            .Take(31)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToList();

        return new
        {
            id = item.Id,
            title = item.Title,
            shortDescription = item.ShortDescription,
            publicationCode = item.ToAdCode(),
            price = FormatPublicationPrice(item.Currency, item.Price, item.OperationType, "N0"),
            priceTooltip = FormatPublicationPrice(item.Currency, item.Price, item.OperationType, "N0"),
            operationLabel = item.OperationType?.ToDisplayName(),
            categoryLabel = item.Category?.Name,
            detailsUrl = BuildPublicationDetailsUrl(item.Id, includeDebug),
            videoUrl = item.PrimaryVideoUrl,
            isVideoPrimary = item.IsVideoPrimary,
            images,
            groupName = item.Group.ToDisplayName(),
            isFavorite
        };
    }

    private static string FormatPublicationPrice(string? currency, decimal price, PublicationOperationType? operationType, string numericFormat)
    {
        var displayCurrency = NormalizeCurrency(currency);
        var period = operationType switch
        {
            PublicationOperationType.Alquiler => " / mes",
            PublicationOperationType.Temporario => " / día",
            _ => string.Empty
        };

        return $"{displayCurrency} {price.ToString(numericFormat, CultureInfo.GetCultureInfo("es-AR"))}{period}";
    }
}

public sealed record DirectVideoUploadRequest(string? FileName, string? ContentType, long ContentLength, bool ProcessOnServer);
public sealed record ExpressAnalyzeRequest(string? Description, List<string>? ImageUrls, string? VideoUrl);
public sealed record ConfirmDirectVideoUploadRequest(string PublicUrl, string ContentType, long ContentLength);
public sealed record VisitorExperienceEventRequest(string? EventName, string? Button, string? Route);
public sealed record VideoUploadFailureReport(
    string? Stage,
    string? Message,
    int? StatusCode,
    string? FileName,
    string? ContentType,
    long? ContentLength);
