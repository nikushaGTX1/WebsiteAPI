using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using Website_API.Data;
using Website_API.DTO;
using Website_API.Models;
using Website_API.Services;

namespace Website_API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ApartmentsController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly SupabaseStorageService _storageService;
    private readonly GoogleNearbyPlacesService _nearbyPlacesService;
    private readonly IOutputCacheStore _outputCache;
    private readonly ILogger<ApartmentsController> _logger;
    private readonly ApartmentMatchQueue _matchQueue;
    private readonly WalkingRouteQueue _walkingRoutes;

    public ApartmentsController(
        AppDbContext context,
        GoogleNearbyPlacesService nearbyPlacesService,
        SupabaseStorageService storageService,
        IOutputCacheStore outputCache,
        ILogger<ApartmentsController> logger,
        ApartmentMatchQueue matchQueue,
        WalkingRouteQueue walkingRoutes)
    {
        _logger = logger;
        _matchQueue = matchQueue;
        _walkingRoutes = walkingRoutes;
        _context = context;
        _nearbyPlacesService = nearbyPlacesService;
        _storageService = storageService;
        _outputCache = outputCache;
    }

    [HttpGet]
    [OutputCache(PolicyName = "Apartments")]
    public async Task<IActionResult> GetApartments(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? city = null,
        [FromQuery] string? region = null,
        [FromQuery] string? district = null,
        [FromQuery] string? street = null,
        [FromQuery(Name = "street_id")] long? streetId = null,
        [FromQuery] string? search = null,
        [FromQuery] decimal? minPrice = null,
        [FromQuery] decimal? maxPrice = null,
        [FromQuery] int? minBedrooms = null,
        [FromQuery] int? minBathrooms = null,
        [FromQuery] double? minSize = null,
        [FromQuery] double? maxSize = null,
        [FromQuery] bool? hasElevator = null,
        [FromQuery] bool? hasParking = null,
        [FromQuery] bool? hasBalcony = null,
        [FromQuery] bool? hasAirConditioning = null,
        [FromQuery] bool? isPetFriendly = null,
        [FromQuery] bool? isFurnished = null,
        CancellationToken cancellationToken = default)
    {
        page = Math.Clamp(page, 1, 10_000);
        pageSize = Math.Clamp(pageSize, 1, 100);

        if (minPrice.HasValue && maxPrice.HasValue &&
            minPrice.Value > maxPrice.Value)
        {
            return BadRequest(new
            {
                message = "minPrice cannot be greater than maxPrice."
            });
        }

        if (minSize.HasValue && maxSize.HasValue &&
            minSize.Value > maxSize.Value)
        {
            return BadRequest(new
            {
                message = "minSize cannot be greater than maxSize."
            });
        }

        var query = ApartmentCatalogue.Published(_context.Apartments.AsNoTracking());

        if (!string.IsNullOrWhiteSpace(city))
        {
            var value =
                GeorgianLocationTranslations.FindEnglishCity(city) ?? city.Trim();
            query = query.Where(a => EF.Functions.ILike(a.City, value));
        }
        if (!string.IsNullOrWhiteSpace(region))
        {
            var value =
                GeorgianLocationTranslations.FindEnglishRegion(region) ??
                region.Trim();
            query = query.Where(a => EF.Functions.ILike(a.Region, value));
        }
        if (!string.IsNullOrWhiteSpace(district))
        {
            var value =
                GeorgianLocationTranslations.FindEnglishDistrict(district) ??
                district.Trim();
            query = query.Where(a => EF.Functions.ILike(a.District, value));
        }
        if (!string.IsNullOrWhiteSpace(street))
        {
            var value =
                GeorgianStreetTranslations.FindEnglish(street) ??
                GeorgianStreetTranslations.FindEnglishPartial(street) ??
                street.Trim();
            var pattern = $"%{value}%";
            query = query.Where(a =>
                EF.Functions.ILike(a.Street, pattern) ||
                (a.Address != null && EF.Functions.ILike(a.Address, pattern)));
        }
        if (streetId.HasValue)
            query = query.Where(apartment => apartment.StreetId == streetId.Value);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim()}%";
            var translatedDistrict =
                GeorgianLocationTranslations.FindEnglishDistrict(search);
            var translatedStreet =
                GeorgianStreetTranslations.FindEnglish(search) ??
                GeorgianStreetTranslations.FindEnglishPartial(search);
            var districtPattern = translatedDistrict is null
                ? null
                : $"%{translatedDistrict}%";
            var streetPattern = translatedStreet is null
                ? null
                : $"%{translatedStreet}%";

            query = query.Where(a =>
                EF.Functions.ILike(a.Title, pattern) ||
                EF.Functions.ILike(a.Description, pattern) ||
                EF.Functions.ILike(a.City, pattern) ||
                EF.Functions.ILike(a.Region, pattern) ||
                EF.Functions.ILike(a.District, pattern) ||
                EF.Functions.ILike(a.Street, pattern) ||
                (a.Address != null && EF.Functions.ILike(a.Address, pattern)) ||
                (districtPattern != null &&
                    EF.Functions.ILike(a.District, districtPattern)) ||
                (streetPattern != null &&
                    (EF.Functions.ILike(a.Street, streetPattern) ||
                     (a.Address != null &&
                        EF.Functions.ILike(a.Address, streetPattern)))));
        }
        if (minPrice.HasValue)
            query = query.Where(a => a.Price >= minPrice.Value);
        if (maxPrice.HasValue)
            query = query.Where(a => a.Price <= maxPrice.Value);
        if (minBedrooms.HasValue)
            query = query.Where(a => a.Bedrooms >= minBedrooms.Value);
        if (minBathrooms.HasValue)
            query = query.Where(a => a.Bathrooms >= minBathrooms.Value);
        if (minSize.HasValue)
            query = query.Where(a => a.SizeSquareMeters >= minSize.Value);
        if (maxSize.HasValue)
            query = query.Where(a => a.SizeSquareMeters <= maxSize.Value);
        if (hasElevator.HasValue)
            query = query.Where(a => a.HasElevator == hasElevator.Value);
        if (hasParking.HasValue)
            query = query.Where(a => a.HasParking == hasParking.Value);
        if (hasBalcony.HasValue)
            query = query.Where(a => a.HasBalcony == hasBalcony.Value);
        if (hasAirConditioning.HasValue)
            query = query.Where(a => a.HasAirConditioning == hasAirConditioning.Value);
        if (isPetFriendly.HasValue)
            query = query.Where(a => a.IsPetFriendly == isPetFriendly.Value);
        if (isFurnished.HasValue)
            query = query.Where(a => a.IsFurnished == isFurnished.Value);

        var apartments = await query
            .OrderByDescending(apartment => apartment.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        await Parallel.ForEachAsync(
            apartments,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 8,
                CancellationToken = cancellationToken
            },
            async (apartment, token) =>
            {
                apartment.ImageUrl =
                    await _storageService.CreateSignedUrlAsync(
                        apartment.ImageUrl,
                        SupabaseStorageService.ListingPhotoUrlSeconds,
                        token);
            });

        return Ok(apartments);
    }

    [HttpGet("{id:int}")]
    [OutputCache(PolicyName = "Apartments")]
    public async Task<IActionResult> GetApartment(
        int id,
        CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var staff = User.IsInRole("Admin") || User.IsInRole("Manager") || User.IsInRole("Agent");
        var manager = User.IsInRole("Admin") || User.IsInRole("Manager");
        var apartment = await _context.Apartments
            .Include(apartment => apartment.Images)
            .AsNoTracking()
            .FirstOrDefaultAsync(
                apartment => apartment.Id == id &&
                    (apartment.IsApproved || staff || (userId != null && apartment.UploadedByUserId == userId)) &&
                    (manager || apartment.UploadedByUserId == userId || !_context.OwnerSubmissions.Any(s => s.IsGeneralSubmission && s.PublishedApartmentId == apartment.Id && s.Status != "sent")) &&
                    !EF.Functions.ILike(apartment.Description, "%Source: https://www.myhome.ge/%") &&
                    !EF.Functions.ILike(apartment.Description, "%Source: https://home.ss.ge/%"),
                cancellationToken);

        if (apartment is null)
        {
            return NotFound(new
            {
                message = "Apartment not found"
            });
        }

        return Ok(await ToResponseAsync(
            apartment,
            includeGallery: true,
            cancellationToken));
    }

    [Authorize]
    [HttpPost]
    public async Task<IActionResult> CreateApartment(
        [FromForm] CreateApartmentDto dto,
        CancellationToken cancellationToken)
    {
        if (IsScrapedSource(dto.Description))
        {
            return BadRequest(new
            {
                message = "Scraped source listings cannot be published as Velven apartments."
            });
        }

        var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(currentUserId)) return Unauthorized();
        var uploadedByUserId = User.IsInRole("Admin") && !string.IsNullOrWhiteSpace(dto.UploadedByUserId)
            ? dto.UploadedByUserId.Trim()
            : currentUserId;
        if (uploadedByUserId is not null &&
            !await _context.Users.AnyAsync(
                user => user.Id == uploadedByUserId,
                cancellationToken))
        {
            return BadRequest(new { message = "Uploader user is not valid." });
        }

        // Reject exact copies, including listings still waiting for review. This also stops
        // a double-clicked Publish from creating two identical apartments.
        var district = dto.District.Trim();
        var duplicate = await _context.Apartments
            .AsNoTracking()
            .Where(apartment =>
                apartment.District == district &&
                apartment.Price == dto.Price &&
                apartment.SizeSquareMeters == dto.SizeSquareMeters &&
                apartment.Rooms == dto.Rooms &&
                apartment.Bedrooms == dto.Bedrooms &&
                apartment.Floor == dto.Floor &&
                apartment.TotalFloors == dto.TotalFloors)
            .Select(apartment => new { apartment.Id, apartment.IsApproved })
            .FirstOrDefaultAsync(cancellationToken);

        // The same MyHome listing imported twice.
        var myHomeIdForCheck = string.IsNullOrWhiteSpace(dto.MyHomeId) ? null : dto.MyHomeId.Trim();
        if (duplicate is null && myHomeIdForCheck is not null)
        {
            duplicate = await _context.Apartments.AsNoTracking()
                .Where(apartment => apartment.MyHomeId == myHomeIdForCheck)
                .Select(apartment => new { apartment.Id, apartment.IsApproved })
                .FirstOrDefaultAsync(cancellationToken);
        }

        // The same home with a slightly different price (prices change; the home does not):
        // same district and street, same building when both give one, area within 1 m²,
        // same number of rooms and the same floor.
        if (duplicate is null && dto.SizeSquareMeters > 0)
        {
            var street = dto.Street?.Trim() ?? string.Empty;
            var building = dto.BuildingNumber?.Trim() ?? string.Empty;
            var candidates = await _context.Apartments.AsNoTracking()
                .Where(apartment =>
                    apartment.District == district &&
                    apartment.Rooms == dto.Rooms &&
                    apartment.Floor == dto.Floor &&
                    apartment.SizeSquareMeters >= dto.SizeSquareMeters - 1 &&
                    apartment.SizeSquareMeters <= dto.SizeSquareMeters + 1 &&
                    ((dto.StreetId != null && apartment.StreetId == dto.StreetId) ||
                     (street != "" && apartment.Street == street)))
                .Select(apartment => new { apartment.Id, apartment.IsApproved, apartment.BuildingNumber })
                .ToListAsync(cancellationToken);
            var match = candidates.FirstOrDefault(candidate =>
                building == "" || string.IsNullOrWhiteSpace(candidate.BuildingNumber) ||
                string.Equals(candidate.BuildingNumber.Trim(), building, StringComparison.OrdinalIgnoreCase));
            if (match is not null) duplicate = new { match.Id, match.IsApproved };
        }

        if (duplicate is not null)
        {
            // A listing still in review is not public: only staff learn its number.
            var showId = duplicate.IsApproved || User.IsInRole("Admin") || User.IsInRole("Manager") || User.IsInRole("Agent");
            return Conflict(new
            {
                message = duplicate.IsApproved
                    ? $"Duplicate Found. This apartment is already listed (#{duplicate.Id})."
                    : showId
                        ? $"Duplicate Found. This apartment is already waiting for review (#{duplicate.Id})."
                        : "Duplicate Found. This apartment is already waiting for review.",
                duplicateId = showId ? duplicate.Id : (int?)null
            });
        }

        // A listing made from an owner link goes to the review queue like any other upload:
        // only managers and admins publish directly.
        var isElevated = User.IsInRole("Admin") || User.IsInRole("Manager");
        OwnerSubmission? ownerSubmission = null;
        if (dto.OwnerSubmissionId is long submissionId)
        {
            ownerSubmission = await _context.OwnerSubmissions.FirstOrDefaultAsync(
                submission => submission.Id == submissionId &&
                    (isElevated || submission.AgentUserId == currentUserId) &&
                    submission.Status != "published" &&
                    submission.Status != "rejected",
                cancellationToken);
            if (ownerSubmission is null || ownerSubmission.IsGeneralSubmission)
                return BadRequest(new { message = "This owner submission is not available for publishing." });
        }

        // Street and exact point are optional, but when the form sends them they must be kept:
        // nearby walking times, the detail map and area search all read them.
        CanonicalStreet? canonicalStreet = null;
        if (dto.StreetId.HasValue)
        {
            canonicalStreet = await _context.CanonicalStreets
                .AsNoTracking()
                .FirstOrDefaultAsync(street =>
                    street.Id == dto.StreetId.Value &&
                    (street.GeometryStatus == "approved" ||
                        street.Source == OfficialStreetCatalog.Source),
                    cancellationToken);
        }
        if (dto.PropertyLatitude.HasValue != dto.PropertyLongitude.HasValue ||
            dto.PropertyLatitude is < -90 or > 90 ||
            dto.PropertyLongitude is < -180 or > 180)
        {
            return BadRequest(new { message = "Property latitude and longitude must be supplied together and be valid." });
        }

        List<string> storedImagePaths = [];

        try
        {
            storedImagePaths = await UploadImagesAsync(
                dto.Images,
                cancellationToken);

            var apartment = new Apartment
            {
                // Basic information
                MyHomeId = string.IsNullOrWhiteSpace(dto.MyHomeId) ? null : dto.MyHomeId.Trim(),
                Title = dto.Title,
                TitleEn = ListingTextNormalizer.CleanTitle(dto.TitleEn),
                TitleKa = ListingTextNormalizer.CleanTitle(dto.TitleKa),
                TitleRu = ListingTextNormalizer.CleanTitle(dto.TitleRu),
                Description = SanitizeVerifiedTag(dto.Description),
                Price = dto.Price,
                Address = string.IsNullOrWhiteSpace(dto.Address) ? null : ListingTextNormalizer.CleanAddress(dto.Address),
                PhoneNumber = string.IsNullOrWhiteSpace(dto.PhoneNumber)
                    ? null
                    : dto.PhoneNumber.Trim(),
                ImageUrl = storedImagePaths.FirstOrDefault(),
                UploadedByUserId = uploadedByUserId,
                IsApproved = isElevated,
                LastConfirmedAt = isElevated ? DateTime.UtcNow : null,
                PublishedAt = isElevated ? DateTime.UtcNow : null,
                Images = storedImagePaths
                    .Select((path, index) => new ApartmentImage
                    {
                        StoragePath = path,
                        SortOrder = index,
                        IsCover = index == 0
                    })
                    .ToList(),

                // Location
                City = dto.City.Trim(),
                Region = dto.Region.Trim(),
                District = dto.District.Trim(),
                Street = canonicalStreet?.NameEn ?? ListingTextNormalizer.CleanAddress(dto.Street) ?? string.Empty,
                StreetId = canonicalStreet?.Id,
                BuildingNumber = string.IsNullOrWhiteSpace(dto.BuildingNumber) ? null : dto.BuildingNumber.Trim(),
                Latitude = dto.Latitude ?? dto.PropertyLatitude,
                Longitude = dto.Longitude ?? dto.PropertyLongitude,
                PropertyLatitude = dto.PropertyLatitude,
                PropertyLongitude = dto.PropertyLongitude,

                // Apartment details
                Rooms = dto.Rooms,
                OwnerName = dto.OwnerName?.Trim(),
                OwnerPhoneNumber = dto.OwnerPhoneNumber?.Trim(),
                AgentName = dto.AgentName?.Trim(),
                AgentPhoneNumber = dto.AgentPhoneNumber?.Trim(),
                ParkingCondition = dto.ParkingCondition,
                ParkingPoints = dto.ParkingPoints,
                ViewType = dto.ViewType,
                MinimumRentalPeriod = dto.MinimumRentalPeriod,
                AvailableFrom = ToUtcDate(dto.AvailableFrom),
                MaxOccupants = dto.MaxOccupants,
                Bedrooms = dto.Bedrooms,
                Bathrooms = dto.Bathrooms,
                SizeSquareMeters = dto.SizeSquareMeters,
                Floor = dto.Floor,
                TotalFloors = dto.TotalFloors,

                // Features
                HasElevator = dto.HasElevator,
                HasParking = dto.HasParking,
                HasBalcony = dto.HasBalcony,
                HasBathtub = dto.HasBathtub,
                HasAirConditioning = dto.HasAirConditioning,
                HasDishwasher = dto.HasDishwasher,
                IsPetFriendly = dto.IsPetFriendly,
                HasHomeOfficeSpace = dto.HasHomeOfficeSpace,
                HasLargeKitchen = dto.HasLargeKitchen,
                HasView = dto.HasView,
                IsFurnished = dto.IsFurnished,

                // Lifestyle
                ApartmentStyle = dto.ApartmentStyle,
                NoiseLevel = dto.NoiseLevel,
                Sunlight = dto.Sunlight,

                // Walking times are not taken from the browser: the server measures them
                // (ApartmentWalkingRouteService) right after the listing is saved.
            };
            ApartmentWalkingRouteService.MarkIfLocationChanged(apartment);

            _context.Apartments.Add(apartment);
            await _context.SaveChangesAsync(cancellationToken);
            _walkingRoutes.Enqueue(apartment.Id);

            if (ownerSubmission is not null)
            {
                ownerSubmission.Status = "published";
                ownerSubmission.PublishedApartmentId = apartment.Id;
                ownerSubmission.UpdatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync(cancellationToken);
            }

            await InvalidateApartmentCacheAsync(cancellationToken);
            // Published right away: check it against clients' saved Velven Match searches.
            if (apartment.IsApproved) _matchQueue.Enqueue(apartment.Id);

            return Ok(new
            {
                message = "Apartment created successfully",
                apartment = await ToResponseAsync(
                    apartment,
                    includeGallery: true,
                    cancellationToken)
            });
        }
        catch (StorageUploadException exception)
        {
            await CleanupUploadPathsAsync(storedImagePaths);
            return PhotoUploadFailure(exception);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await CleanupUploadPathsAsync(storedImagePaths);

            _logger.LogError(exception, "Apartment upload failed.");
            return StatusCode(500, new
            {
                message = "The apartment could not be saved. Please try again or contact support.",
                detail = exception.GetBaseException().Message
            });
        }
    }

    // Dates arrive as plain "yyyy-MM-dd" (Kind=Unspecified); PostgreSQL timestamptz only accepts UTC.
    private static DateTime? ToUtcDate(DateTime? value) =>
        value.HasValue ? DateTime.SpecifyKind(value.Value.Date, DateTimeKind.Utc) : null;

    // The "Verified listing" badge is read from this tag, so only staff may set it;
    // anyone else's copy is stripped instead of trusted.
    private string SanitizeVerifiedTag(string description)
    {
        if (User.IsInRole("Admin") || User.IsInRole("Manager") || User.IsInRole("Agent"))
            return description;
        // Repeat until stable: one pass can join fragments into a new tag
        // (e.g. "Verified Verified listing: x listing: y").
        string previous;
        do
        {
            previous = description;
            description = System.Text.RegularExpressions.Regex.Replace(
                description,
                @"\|?\s*Verified\s*listing\s*:\s*\w*",
                string.Empty,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }
        while (description != previous);
        return description;
    }

    private static bool IsScrapedSource(string? description) =>
        description?.Contains(
            "Source: https://www.myhome.ge/",
            StringComparison.OrdinalIgnoreCase) == true ||
        description?.Contains(
            "Source: https://home.ss.ge/",
            StringComparison.OrdinalIgnoreCase) == true;

    // Admins and Managers can edit any listing; other signed-in users (incl. agents) only the
    // listings they uploaded. The row is updated in place: same Id, owner and approval state.
    [Authorize]
    [HttpPut("{id:int}")]
    public async Task<IActionResult> UpdateApartment(
        int id,
        [FromForm] UpdateApartmentDto dto,
        CancellationToken cancellationToken)
    {
        var apartment = await _context.Apartments
            .Include(apartment => apartment.Images)
            .FirstOrDefaultAsync(
                apartment => apartment.Id == id,
                cancellationToken);

        if (apartment is null)
        {
            return NotFound(new
            {
                message = "Apartment not found"
            });
        }

        var editorId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var editorIsStaff = User.IsInRole("Admin") || User.IsInRole("Manager") || User.IsInRole("Agent");
        var editorIsOwner = !string.IsNullOrEmpty(editorId) &&
            (apartment.UploadedByUserId == editorId || apartment.OwnerUserId == editorId);
        if (!User.IsInRole("Admin") && !User.IsInRole("Manager") && !editorIsOwner)
        {
            return Forbid();
        }
        // A property owner's (non-staff) changes are hidden until a manager approves them again.
        var needsReapproval = !editorIsStaff && editorIsOwner;

        CanonicalStreet? canonicalStreet = null;
        if (dto.StreetId.HasValue)
        {
            canonicalStreet = await _context.CanonicalStreets
                .AsNoTracking()
                .Include(street => street.City)
                .Include(street => street.District)
                .FirstOrDefaultAsync(street =>
                    street.Id == dto.StreetId.Value &&
                    (street.GeometryStatus == "approved" ||
                        street.Source == OfficialStreetCatalog.Source),
                    cancellationToken);
            if (canonicalStreet is null)
            {
                return BadRequest(new
                {
                    message = "The selected street_id is not in the canonical street catalog."
                });
            }
        }
        if (dto.PropertyLatitude.HasValue != dto.PropertyLongitude.HasValue ||
            dto.PropertyLatitude is < -90 or > 90 ||
            dto.PropertyLongitude is < -180 or > 180)
        {
            return BadRequest(new { message = "Property latitude and longitude must be supplied together and be valid." });
        }

        // Where the walking times were measured from, before this edit changes anything.
        var previousWalkingOrigin = ApartmentWalkingRouteService.OriginKey(apartment);

        if (Request.Form.ContainsKey("MyHomeId")) {
 var myHomeId = string.IsNullOrWhiteSpace(dto.MyHomeId) ? null : dto.MyHomeId.Trim();
 if (apartment.MyHomeId != myHomeId) { apartment.MyHomeStatus = null; apartment.MyHomeCheckedAt = null; }
 apartment.MyHomeId = myHomeId;
 }
        apartment.Title =
            dto.Title ?? apartment.Title;

        if (dto.TitleEn is not null) apartment.TitleEn = ListingTextNormalizer.CleanTitle(dto.TitleEn);
        if (dto.TitleKa is not null) apartment.TitleKa = ListingTextNormalizer.CleanTitle(dto.TitleKa);
        if (dto.TitleRu is not null) apartment.TitleRu = ListingTextNormalizer.CleanTitle(dto.TitleRu);

        apartment.Description =
            (dto.Description is null ? null : SanitizeVerifiedTag(dto.Description)) ?? apartment.Description;

        apartment.Price =
            dto.Price ?? apartment.Price;

        apartment.Address =
            ListingTextNormalizer.CleanAddress(dto.Address) ?? apartment.Address;

        if (dto.PhoneNumber is not null)
        {
            apartment.PhoneNumber = string.IsNullOrWhiteSpace(dto.PhoneNumber)
                ? null
                : dto.PhoneNumber.Trim();
        }

        // Location
        apartment.City =
            canonicalStreet?.City.NameEn ?? dto.City ?? apartment.City;

        apartment.Region = dto.Region ?? apartment.Region;

        apartment.District =
            canonicalStreet?.District.NameEn ?? dto.District ?? apartment.District;

        apartment.Street =
            canonicalStreet?.NameEn ?? (string.IsNullOrWhiteSpace(dto.Street) ? apartment.Street : ListingTextNormalizer.CleanAddress(dto.Street)!);

        if (canonicalStreet is not null) apartment.StreetId = canonicalStreet.Id;
        apartment.BuildingNumber = dto.BuildingNumber ?? apartment.BuildingNumber;

        apartment.Latitude =
            dto.Latitude ?? apartment.Latitude;

        apartment.Longitude =
            dto.Longitude ?? apartment.Longitude;

        apartment.PropertyLatitude =
            dto.PropertyLatitude ?? apartment.PropertyLatitude;

        apartment.PropertyLongitude =
            dto.PropertyLongitude ?? apartment.PropertyLongitude;

        // Apartment details
        apartment.Rooms =
            dto.Rooms ?? apartment.Rooms;

        apartment.OwnerName = dto.OwnerName?.Trim() ?? apartment.OwnerName;
        apartment.OwnerPhoneNumber = dto.OwnerPhoneNumber?.Trim() ?? apartment.OwnerPhoneNumber;
        apartment.AgentName = dto.AgentName?.Trim() ?? apartment.AgentName;
        apartment.AgentPhoneNumber = dto.AgentPhoneNumber?.Trim() ?? apartment.AgentPhoneNumber;
        apartment.ParkingCondition = dto.ParkingCondition ?? apartment.ParkingCondition;
        apartment.ParkingPoints = dto.ParkingPoints ?? apartment.ParkingPoints;
        apartment.ViewType = dto.ViewType ?? apartment.ViewType;
        apartment.MinimumRentalPeriod = dto.MinimumRentalPeriod ?? apartment.MinimumRentalPeriod;
        apartment.AvailableFrom = ToUtcDate(dto.AvailableFrom) ?? apartment.AvailableFrom;
        apartment.MaxOccupants = dto.MaxOccupants ?? apartment.MaxOccupants;

        apartment.Bedrooms =
            dto.Bedrooms ?? apartment.Bedrooms;

        apartment.Bathrooms =
            dto.Bathrooms ?? apartment.Bathrooms;

        apartment.SizeSquareMeters =
            dto.SizeSquareMeters ?? apartment.SizeSquareMeters;

        apartment.Floor =
            dto.Floor ?? apartment.Floor;

        apartment.TotalFloors =
            dto.TotalFloors ?? apartment.TotalFloors;

        // Features
        apartment.HasElevator =
            dto.HasElevator ?? apartment.HasElevator;

        apartment.HasParking =
            dto.HasParking ?? apartment.HasParking;

        apartment.HasBalcony =
            dto.HasBalcony ?? apartment.HasBalcony;

        apartment.HasBathtub =
            dto.HasBathtub ?? apartment.HasBathtub;

        apartment.HasAirConditioning =
            dto.HasAirConditioning ??
            apartment.HasAirConditioning;

        apartment.HasDishwasher =
            dto.HasDishwasher ??
            apartment.HasDishwasher;

        apartment.IsPetFriendly =
            dto.IsPetFriendly ??
            apartment.IsPetFriendly;

        apartment.HasHomeOfficeSpace =
            dto.HasHomeOfficeSpace ??
            apartment.HasHomeOfficeSpace;

        apartment.HasLargeKitchen =
            dto.HasLargeKitchen ??
            apartment.HasLargeKitchen;

        apartment.HasView =
            dto.HasView ?? apartment.HasView;

        apartment.IsFurnished =
            dto.IsFurnished ?? apartment.IsFurnished;

        // Lifestyle
        apartment.ApartmentStyle =
            dto.ApartmentStyle ?? apartment.ApartmentStyle;

        apartment.NoiseLevel =
            dto.NoiseLevel ?? apartment.NoiseLevel;

        apartment.Sunlight =
            dto.Sunlight ?? apartment.Sunlight;

        // Nearby-place walking times
        // Walking times are the server's: unchanged unless the location changed (then recalculated).
        var walkingLocationChanged = ApartmentWalkingRouteService.MarkIfLocationChanged(apartment, previousWalkingOrigin);

        List<string> newImagePaths = [];
        List<string> removedImagePaths = [];
        ApartmentImage? requestedCover = null;

        if (dto.CoverImageId.HasValue)
        {
            requestedCover = apartment.Images.FirstOrDefault(
                image =>
                    image.Id == dto.CoverImageId.Value &&
                    !dto.RemovedImageIds.Contains(image.Id));

            if (requestedCover is null)
            {
                return BadRequest(new
                {
                    message = "The selected cover image does not belong to this apartment or is being removed."
                });
            }
        }

        try
        {
            var imagesToRemove = apartment.Images
                .Where(image => dto.RemovedImageIds.Contains(image.Id))
                .ToList();

            if (imagesToRemove.Count > 0)
            {
                removedImagePaths.AddRange(
                    imagesToRemove.Select(image => image.StoragePath));
                _context.ApartmentImages.RemoveRange(imagesToRemove);
                foreach (var image in imagesToRemove)
                {
                    apartment.Images.Remove(image);
                }
            }

            newImagePaths = await UploadImagesAsync(
                dto.Images,
                cancellationToken);

            var nextSortOrder = apartment.Images.Count == 0
                ? 0
                : apartment.Images.Max(image => image.SortOrder) + 1;

            foreach (var path in newImagePaths)
            {
                apartment.Images.Add(new ApartmentImage
                {
                    StoragePath = path,
                    SortOrder = nextSortOrder++,
                    IsCover = false
                });
            }

            if (requestedCover is not null)
            {
                foreach (var image in apartment.Images)
                {
                    image.IsCover = image == requestedCover;
                }
            }

            // The edit form sends the whole order (kept photos and new uploads, cover first).
            if (dto.ImageOrder.Count > 0)
            {
                var added = apartment.Images.Where(image => newImagePaths.Contains(image.StoragePath))
                    .OrderBy(image => newImagePaths.IndexOf(image.StoragePath)).ToList();
                var ordered = new List<ApartmentImage>();
                foreach (var token in dto.ImageOrder)
                {
                    ApartmentImage? image = null;
                    if (token.StartsWith("id:") && int.TryParse(token[3..], out var imageId))
                        image = apartment.Images.FirstOrDefault(item => item.Id == imageId);
                    else if (token.StartsWith("new:") && int.TryParse(token[4..], out var newIndex) && newIndex >= 0 && newIndex < added.Count)
                        image = added[newIndex];
                    if (image is not null && !ordered.Contains(image)) ordered.Add(image);
                }
                // Anything the order did not mention keeps its place after the listed photos.
                ordered.AddRange(apartment.Images.Where(image => !ordered.Contains(image)).OrderBy(image => image.SortOrder));
                for (var position = 0; position < ordered.Count; position++)
                {
                    ordered[position].SortOrder = position;
                    ordered[position].IsCover = position == 0;
                }
            }

            if (apartment.Images.Count > 0 &&
                apartment.Images.All(image => !image.IsCover))
            {
                apartment.Images
                    .OrderBy(image => image.SortOrder)
                    .First()
                    .IsCover = true;
            }

            var coverImage = apartment.Images
                .FirstOrDefault(image => image.IsCover);
            apartment.ImageUrl = coverImage?.StoragePath;
            if (needsReapproval)
            {
                apartment.IsApproved = false;
                // An owner edit after an agent approved the submission sends it back for review,
                // so the next Send cannot publish changes nobody checked.
                var approvedSubmissions = await _context.OwnerSubmissions
                    .Where(s => s.PublishedApartmentId == apartment.Id && s.ApprovedAt != null && s.Status != "sent" && s.Status != "rejected")
                    .ToListAsync(cancellationToken);
                foreach (var submission in approvedSubmissions)
                {
                    submission.ApprovedAt = null;
                    submission.ApprovedByUserId = null;
                    submission.VerificationJson = "{}";
                    if (submission.Status == "approved") submission.Status = "contacted";
                    submission.UpdatedAt = DateTime.UtcNow;
                }
            }
            else apartment.LastConfirmedAt = DateTime.UtcNow;

            // Moved: the saved walks belong to the old place. Without them the recalculation
            // measures everything from the new place (it reuses whatever rows it finds).
            if (walkingLocationChanged)
                _context.ApartmentWalkingRoutes.RemoveRange(
                    await _context.ApartmentWalkingRoutes.Where(route => route.ApartmentId == apartment.Id).ToListAsync(cancellationToken));

            await _context.SaveChangesAsync(cancellationToken);
            if (walkingLocationChanged) _walkingRoutes.Enqueue(apartment.Id);
            await InvalidateApartmentCacheAsync(cancellationToken);
            // An edit can make a listing match a saved search, or stop matching one.
            if (apartment.IsApproved) _matchQueue.Enqueue(apartment.Id);

            foreach (var removedImagePath in removedImagePaths)
            {
                await _storageService.DeleteImageAsync(
                    removedImagePath,
                    cancellationToken);
            }

            return Ok(new
            {
                message = "Apartment updated successfully",
                apartment = await ToResponseAsync(
                    apartment,
                    includeGallery: true,
                    cancellationToken)
            });
        }
        catch (StorageUploadException exception)
        {
            await CleanupUploadPathsAsync(newImagePaths);
            return PhotoUploadFailure(exception);
        }
        catch { await CleanupUploadPathsAsync(newImagePaths); throw; }
    }

    /// <summary>
    /// Administrator retry: recalculate one listing's walking routes (Google is called in the
    /// background). Velven Match never triggers this.
    /// </summary>
    [Authorize(Roles = "Admin")]
    [HttpPost("{id:int}/refresh-nearby-places")]
    [HttpPost("{id:int}/walking-routes/recalculate")]
    public async Task<IActionResult> RefreshNearbyPlaces(
        int id,
        CancellationToken cancellationToken)
    {
        var apartment = await _context.Apartments.FirstOrDefaultAsync(item => item.Id == id, cancellationToken);
        if (apartment is null) return NotFound(new { message = "Apartment not found" });
        apartment.WalkingRoutesStatus = WalkingRouteStatus.Pending;
        apartment.WalkingRoutesError = null;
        await _context.SaveChangesAsync(cancellationToken);
        _walkingRoutes.Enqueue(apartment.Id);
        return Accepted(new { message = "Walking routes will be recalculated.", apartment.Id, apartment.WalkingRoutesStatus });
    }

    /// <summary>
    /// Administrator retry for every listing without complete walking routes (never measured,
    /// failed, partial or left pending by a restart). Listings are measured one at a time.
    /// </summary>
    [Authorize(Roles = "Admin")]
    [HttpPost("walking-routes/recalculate-missing")]
    public async Task<IActionResult> RecalculateMissingWalkingRoutes(CancellationToken cancellationToken)
    {
        // Listings on the website only (ApartmentCatalogue.Published): not pending ones, and not the
        // hidden copies imported from myhome.ge / ss.ge. Without this filter one click queued every
        // row in the table, 727 listings.
        var ids = await ApartmentCatalogue.Published(_context.Apartments)
            .Where(item => item.WalkingRoutesStatus != WalkingRouteStatus.Completed)
            .OrderBy(item => item.Id)
            .Select(item => item.Id)
            .ToListAsync(cancellationToken);
        if (ids.Count > 0)
            await _context.Apartments.Where(item => ids.Contains(item.Id))
                .ExecuteUpdateAsync(set => set.SetProperty(item => item.WalkingRoutesStatus, WalkingRouteStatus.Pending), cancellationToken);
        foreach (var id in ids) _walkingRoutes.Enqueue(id);
        return Accepted(new { queued = ids.Count });
    }

    /// <summary>Saved walking routes of one listing (status, destinations, minutes, metres).</summary>
    [Authorize(Roles = "Admin,Manager")]
    [HttpGet("{id:int}/walking-routes")]
    public async Task<IActionResult> GetWalkingRoutes(int id, CancellationToken cancellationToken)
    {
        var apartment = await _context.Apartments.AsNoTracking()
            .Where(item => item.Id == id)
            .Select(item => new { item.Id, item.WalkingRoutesStatus, item.WalkingRoutesCalculatedAt, item.WalkingRoutesError })
            .FirstOrDefaultAsync(cancellationToken);
        if (apartment is null) return NotFound(new { message = "Apartment not found" });
        var routes = await _context.ApartmentWalkingRoutes.AsNoTracking()
            .Where(route => route.ApartmentId == id)
            .OrderBy(route => route.Category).ThenBy(route => route.DurationSeconds)
            .ToListAsync(cancellationToken);
        return Ok(new { apartment, routes });
    }

    [Authorize(Roles = "Admin,Manager")]
    [HttpGet("pending")]
    public async Task<IActionResult> GetPendingApartments(
        CancellationToken cancellationToken)
    {
        var apartments = await _context.Apartments
            .Include(apartment => apartment.Images)
            .Include(apartment => apartment.UploadedByUser)
            .AsNoTracking()
            .Where(apartment => !apartment.IsApproved)
            .OrderByDescending(apartment => apartment.CreatedAt)
            .ToListAsync(cancellationToken);

        var result = new List<object>();
        foreach (var apartment in apartments)
        {
            result.Add(new
            {
                id = apartment.Id,
                apartment = await ToResponseAsync(apartment, includeGallery: true, cancellationToken),
                status = "pending",
                submittedAt = apartment.CreatedAt,
                submittedByUserId = apartment.UploadedByUserId,
                submittedByName = apartment.UploadedByUser?.FullName
                    ?? apartment.UploadedByUser?.UserName
                    ?? "Unknown user",
                submittedByEmail = apartment.UploadedByUser?.Email ?? string.Empty,
                submittedByPhone = apartment.UploadedByUser?.PhoneNumber,
                submittedByPicture = await SignedPictureAsync(apartment.UploadedByUser?.ProfilePicture, cancellationToken),
                submittedByIsAgent = apartment.UploadedByUser?.IsAgent ?? false,
            });
        }

        return Ok(result);
    }

    // Fills in the walking time to the nearest EV charger for listings that
    // were uploaded before chargers were tracked.
    // Re-measures nearby walking times (metro, gym, park, school, kindergarten,
    // university, EV charger) from each listing's pin. Only shorter times are saved,
    // so a bad earlier measurement is corrected and nothing gets worse.
    // Pass skip to continue with the next page.
    [Authorize(Roles = "Admin,Manager")]
    [HttpPost("refresh-gym-distances")]
    [HttpPost("refresh-nearby-distances")]
    public async Task<IActionResult> RefreshNearbyDistances(
        [FromQuery] int skip = 0,
        CancellationToken cancellationToken = default)
    {
        const int pageSize = 8;
        var query = _context.Apartments
            .Where(apartment => apartment.PropertyLatitude != null || apartment.Latitude != null);
        var total = await query.CountAsync(cancellationToken);
        var apartments = await query
            .OrderBy(apartment => apartment.Id)
            .Skip(Math.Max(0, skip))
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        var fields = new (string Type, string Key, Func<Apartment, int?> Get, Action<Apartment, int> Set)[]
        {
            ("subway_station", "metroDistanceMinutes", a => a.MetroDistanceMinutes, (a, v) => a.MetroDistanceMinutes = v),
            ("gym", "gymDistanceMinutes", a => a.GymDistanceMinutes, (a, v) => a.GymDistanceMinutes = v),
            ("park", "parkDistanceMinutes", a => a.ParkDistanceMinutes, (a, v) => a.ParkDistanceMinutes = v),
            ("school", "schoolDistanceMinutes", a => a.SchoolDistanceMinutes, (a, v) => a.SchoolDistanceMinutes = v),
            ("preschool", "kindergartenDistanceMinutes", a => a.KindergartenDistanceMinutes, (a, v) => a.KindergartenDistanceMinutes = v),
            ("university", "universityDistanceMinutes", a => a.UniversityDistanceMinutes, (a, v) => a.UniversityDistanceMinutes = v),
            ("electric_vehicle_charging_station", "evChargerDistanceMinutes", a => a.EvChargerDistanceMinutes, (a, v) => a.EvChargerDistanceMinutes = v),
            ("supermarket", "groceryDistanceMinutes", a => a.GroceryDistanceMinutes, (a, v) => a.GroceryDistanceMinutes = v),
            ("pharmacy", "pharmacyDistanceMinutes", a => a.PharmacyDistanceMinutes, (a, v) => a.PharmacyDistanceMinutes = v),
            ("cafe", "cafeDistanceMinutes", a => a.CafeDistanceMinutes, (a, v) => a.CafeDistanceMinutes = v),
            ("pet_store", "petStoreDistanceMinutes", a => a.PetStoreDistanceMinutes, (a, v) => a.PetStoreDistanceMinutes = v),
            ("veterinary_care", "veterinaryDistanceMinutes", a => a.VeterinaryDistanceMinutes, (a, v) => a.VeterinaryDistanceMinutes = v),
        };

        var updated = 0;
        foreach (var apartment in apartments)
        {
            var latitude = apartment.PropertyLatitude ?? apartment.Latitude;
            var longitude = apartment.PropertyLongitude ?? apartment.Longitude;
            if (latitude is null || longitude is null) continue;

            var results = await Task.WhenAll(fields.Select(field =>
                _nearbyPlacesService.FindNearestWalkAsync(
                    latitude.Value, longitude.Value, field.Type, cancellationToken)));

            var names = NearbyPlaceNamesJson.Read(apartment.NearbyPlaceNames);
            var changed = false;
            for (var i = 0; i < fields.Length; i++)
            {
                var minutes = results[i]?.Minutes;
                if (minutes is null) continue;
                var current = fields[i].Get(apartment);
                if (current is not null && minutes >= current) continue;
                fields[i].Set(apartment, minutes.Value);
                if (!string.IsNullOrWhiteSpace(results[i]!.Name)) names[fields[i].Key] = results[i]!.Name!;
                changed = true;
            }
            if (changed) apartment.NearbyPlaceNames = NearbyPlaceNamesJson.Write(names);
            if (changed) updated++;
        }

        if (updated > 0)
        {
            await _context.SaveChangesAsync(cancellationToken);
            await InvalidateApartmentCacheAsync(cancellationToken);
        }

        var nextSkip = skip + apartments.Count;
        return Ok(new
        {
            message = $"Nearby walking times improved for {updated} of {apartments.Count} listing(s).",
            updated,
            checkedCount = apartments.Count,
            nextSkip = nextSkip < total ? nextSkip : (int?)null,
        });
    }

    [Authorize(Roles = "Admin,Manager")]
    [HttpPost("refresh-ev-chargers")]
    public async Task<IActionResult> RefreshEvChargerDistances(
        CancellationToken cancellationToken)
    {
        var apartments = await _context.Apartments
            .Where(apartment =>
                apartment.EvChargerDistanceMinutes == null &&
                (apartment.PropertyLatitude != null || apartment.Latitude != null))
            .OrderByDescending(apartment => apartment.CreatedAt)
            .Take(60)
            .ToListAsync(cancellationToken);

        var updated = 0;
        foreach (var apartment in apartments)
        {
            var latitude = apartment.PropertyLatitude ?? apartment.Latitude;
            var longitude = apartment.PropertyLongitude ?? apartment.Longitude;
            if (latitude is null || longitude is null) continue;

            var minutes = await _nearbyPlacesService.FindEvChargerWalkingMinutesAsync(
                (double)latitude.Value,
                (double)longitude.Value,
                cancellationToken);
            if (minutes is null) continue;

            apartment.EvChargerDistanceMinutes = minutes;
            updated++;
        }

        if (updated > 0)
        {
            await _context.SaveChangesAsync(cancellationToken);
            await InvalidateApartmentCacheAsync(cancellationToken);
        }

        return Ok(new
        {
            message = $"EV charger walking times updated for {updated} of {apartments.Count} listing(s).",
            updated,
            checkedCount = apartments.Count,
        });
    }

    // The signed-in user's own uploads, published and awaiting review, for "My listings".
    // The public list hides the uploader, so the client cannot work this out itself.
    [Authorize]
    [HttpGet("mine")]
    public async Task<IActionResult> GetMyApartments(CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Unauthorized();

        var apartments = await _context.Apartments
            .AsNoTracking()
            .Include(apartment => apartment.Images)
            .Where(apartment => apartment.UploadedByUserId == userId || apartment.OwnerUserId == userId)
            // Same exclusion as the public list: scraped myhome/ss imports saved under the
            // agent's account are not the agent's own listings.
            .Where(apartment =>
                !EF.Functions.ILike(apartment.Description, "%Source: https://www.myhome.ge/%") &&
                !EF.Functions.ILike(apartment.Description, "%Source: https://home.ss.ge/%"))
            .OrderByDescending(apartment => apartment.Id)
            .ToListAsync(cancellationToken);

        var result = new List<object>(apartments.Count);
        foreach (var apartment in apartments)
            result.Add(await ToResponseAsync(apartment, includeGallery: false, cancellationToken));
        return Ok(result);
    }

    // Public: an agent's published listings for their profile page. The public list hides
    // the uploader, so the profile could only guess by name and missed most listings.
    [HttpGet("by-agent/{userId}")]
    public async Task<IActionResult> GetAgentApartments(string userId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(userId)) return BadRequest();

        var apartments = await _context.Apartments
            .AsNoTracking()
            .Include(apartment => apartment.Images)
            .Where(apartment => apartment.IsApproved && apartment.UploadedByUserId == userId)
            .Where(apartment =>
                !EF.Functions.ILike(apartment.Description, "%Source: https://www.myhome.ge/%") &&
                !EF.Functions.ILike(apartment.Description, "%Source: https://home.ss.ge/%"))
            .OrderByDescending(apartment => apartment.Id)
            .ToListAsync(cancellationToken);

        var result = new List<object>(apartments.Count);
        foreach (var apartment in apartments)
            result.Add(await ToResponseAsync(apartment, includeGallery: false, cancellationToken));
        return Ok(result);
    }

    // Staff-only uploader details for published listings. Kept out of the
    // public (output-cached) list response so uploader contacts never leak.
    [Authorize(Roles = "Admin,Manager")]
    [HttpGet("uploaders")]
    public async Task<IActionResult> GetApartmentUploaders(
        CancellationToken cancellationToken)
    {
        var rows = await _context.Apartments
            .AsNoTracking()
            .Where(apartment => apartment.IsApproved)
            .Select(apartment => new
            {
                apartmentId = apartment.Id,
                userId = apartment.UploadedByUserId,
                name = apartment.UploadedByUser != null
                    ? apartment.UploadedByUser.FullName ?? apartment.UploadedByUser.UserName
                    : null,
                email = apartment.UploadedByUser != null ? apartment.UploadedByUser.Email : null,
                phone = apartment.UploadedByUser != null ? apartment.UploadedByUser.PhoneNumber : null,
                picture = apartment.UploadedByUser != null ? apartment.UploadedByUser.ProfilePicture : null,
                isAgent = apartment.UploadedByUser != null && apartment.UploadedByUser.IsAgent,
                imageCount = apartment.Images.Count,
            })
            .ToListAsync(cancellationToken);

        // Profile photos are private storage paths: sign each one once so browsers can load it.
        var signed = new Dictionary<string, string?>();
        foreach (var path in rows.Select(row => row.picture).Where(path => !string.IsNullOrWhiteSpace(path)).Distinct())
            signed[path!] = await SignedPictureAsync(path, cancellationToken);
        return Ok(rows.Select(row => new
        {
            row.apartmentId,
            row.userId,
            row.name,
            row.email,
            row.phone,
            picture = row.picture != null && signed.TryGetValue(row.picture, out var url) ? url : null,
            row.isAgent,
            row.imageCount,
        }));
    }

    /// <summary>
    /// "Still available": the uploader (or the owner, or a manager) confirms the listing is still
    /// on the market. Resets the 6-day reminder shown on rentals in "My listings".
    /// </summary>
    [Authorize]
    [HttpPost("{id:int}/confirm-available")]
    public async Task<IActionResult> ConfirmAvailable(int id, CancellationToken cancellationToken)
    {
        var apartment = await _context.Apartments.FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (apartment is null) return NotFound(new { message = "Apartment not found" });
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var own = !string.IsNullOrEmpty(userId) && (apartment.UploadedByUserId == userId || apartment.OwnerUserId == userId);
        if (!own && !User.IsInRole("Admin") && !User.IsInRole("Manager")) return Forbid();
        apartment.LastConfirmedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);
        await InvalidateApartmentCacheAsync(cancellationToken);
        return Ok(new { lastConfirmedAt = apartment.LastConfirmedAt });
    }

    [Authorize(Roles = "Admin,Manager")]
    [HttpPost("{id:int}/approve")]
    public async Task<IActionResult> ApproveApartment(
        int id,
        CancellationToken cancellationToken)
    {
        var apartment = await _context.Apartments
            .Include(apartment => apartment.Images)
            .FirstOrDefaultAsync(apartment => apartment.Id == id, cancellationToken);
        if (apartment is null) return NotFound(new { message = "Apartment not found" });

        if (await _context.OwnerSubmissions.AnyAsync(x => x.IsGeneralSubmission && x.PublishedApartmentId == id && x.Status != "sent", cancellationToken))
            return Conflict(new { message = "ეს ბინა დაამტკიცეთ და გააგზავნეთ მესაკუთრის განაცხადების გვერდიდან." });
        apartment.IsApproved = true;
        apartment.LastConfirmedAt = DateTime.UtcNow;
        apartment.PublishedAt ??= DateTime.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);
        await InvalidateApartmentCacheAsync(cancellationToken);
        // Now public: check it against clients' saved Velven Match searches.
        _matchQueue.Enqueue(apartment.Id);
        // Hidden listings are skipped by the bulk refresh; one that was never fully measured is
        // measured now that it is live.
        if (apartment.WalkingRoutesStatus != WalkingRouteStatus.Completed &&
            apartment.WalkingRoutesStatus != WalkingRouteStatus.Pending)
            _walkingRoutes.Enqueue(apartment.Id);

        return Ok(new
        {
            message = "Apartment confirmed and published.",
            apartment = await ToResponseAsync(apartment, includeGallery: true, cancellationToken)
        });
    }

    [Authorize]
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> DeleteApartment(
        int id,
        CancellationToken cancellationToken)
    {
        var apartment = await _context.Apartments
            .Include(apartment => apartment.Images)
            .FirstOrDefaultAsync(
                apartment => apartment.Id == id,
                cancellationToken);

        if (apartment is null)
        {
            return NotFound(new
            {
                message = "Apartment not found"
            });
        }

        // Admins delete anything. Agents and managers delete the listings they uploaded;
        // managers may also decline any listing still waiting for approval.
        var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var isOwnListing = !string.IsNullOrEmpty(currentUserId) &&
            (apartment.UploadedByUserId == currentUserId || apartment.OwnerUserId == currentUserId);
        if (!User.IsInRole("Admin") && !isOwnListing &&
            !(User.IsInRole("Manager") && !apartment.IsApproved))
        {
            return Forbid();
        }

        var storedImagePaths = apartment.Images
            .Select(image => image.StoragePath)
            .Append(apartment.ImageUrl)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        _context.Apartments.Remove(apartment);
        await _context.SaveChangesAsync(cancellationToken);
        await InvalidateApartmentCacheAsync(cancellationToken);

        // Delete the file only after the database record was deleted.
        await Parallel.ForEachAsync(
            storedImagePaths,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken
            },
            async (path, token) =>
                await _storageService.DeleteImageAsync(path, token));

        return Ok(new
        {
            message = "Apartment deleted successfully"
        });
    }

    /// <summary>A loadable (signed) URL for a profile photo path; full URLs are returned as they are.</summary>
    private async Task<string?> SignedPictureAsync(string? path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return path;
        try { return await _storageService.CreateSignedUrlAsync(path, 604800, cancellationToken); }
        catch { return null; }
    }

    private ValueTask InvalidateApartmentCacheAsync(
        CancellationToken cancellationToken)
    {
        return _outputCache.EvictByTagAsync(
            "apartments",
            cancellationToken);
    }

    private async Task<object> ToResponseAsync(
        Apartment apartment,
        bool includeGallery,
        CancellationToken cancellationToken)
    {
        var canSeeOwnerContact =
            User.Identity?.IsAuthenticated == true &&
            (User.IsInRole("Admin") ||
             User.IsInRole("Agent") ||
             User.IsInRole("Manager") ||
             (!string.IsNullOrEmpty(apartment.UploadedByUserId) &&
              apartment.UploadedByUserId == User.FindFirstValue(ClaimTypes.NameIdentifier)));

        var orderedImages = apartment.Images
            .OrderBy(image => image.SortOrder)
            .ThenBy(image => image.Id)
            .ToList();

        var coverPath = orderedImages
            .FirstOrDefault(image => image.IsCover)?
            .StoragePath ?? apartment.ImageUrl;

        var signedImageUrl =
            await _storageService.CreateSignedUrlAsync(
                coverPath,
                SupabaseStorageService.ListingPhotoUrlSeconds,
                cancellationToken);

        object[] images = [];

        if (includeGallery && orderedImages.Count > 0)
        {
            images = await Task.WhenAll(
                orderedImages.Select(async image => (object)new
                {
                    image.Id,
                    image.SortOrder,
                    image.IsCover,
                    Url = await _storageService.CreateSignedUrlAsync(
                        image.StoragePath,
                        SupabaseStorageService.ListingPhotoUrlSeconds,
                        cancellationToken)
                }));
        }

        return new
        {
            apartment.Id,
            apartment.Title,
            apartment.Description,
            apartment.Price,
            apartment.Address,
            apartment.PhoneNumber,
            apartment.MyHomeId,
            apartment.MyHomeStatus,
            apartment.MyHomeCheckedAt,

            // Owner contact is private: only the owner, agents, managers and admins receive it.
            OwnerName = canSeeOwnerContact ? apartment.OwnerName : null,
            OwnerPhoneNumber = canSeeOwnerContact ? apartment.OwnerPhoneNumber : null,
            apartment.AgentName,
            apartment.AgentPhoneNumber,
            apartment.ParkingCondition,
            apartment.ParkingPoints,
            apartment.ViewType,
            apartment.MinimumRentalPeriod,
            apartment.AvailableFrom,
            apartment.MaxOccupants,

            // Return a temporary signed URL, not the stored object path.
            ImageUrl = signedImageUrl,
            Images = images,
            apartment.IsApproved,
            LastConfirmedAt = apartment.LastConfirmedAt ?? (apartment.IsApproved ? apartment.CreatedAt : (DateTime?)null),

            apartment.CreatedAt,

            apartment.City,
            apartment.Region,
            apartment.District,
            apartment.Street,
            apartment.StreetId,
            apartment.BuildingNumber,
            apartment.Latitude,
            apartment.Longitude,
            apartment.PropertyLatitude,
            apartment.PropertyLongitude,

            apartment.Rooms,
            apartment.Bedrooms,
            apartment.Bathrooms,
            apartment.SizeSquareMeters,
            apartment.Floor,
            apartment.TotalFloors,

            apartment.HasElevator,
            HasParking = ListingParking.Has(apartment),
            apartment.HasBalcony,
            apartment.HasBathtub,
            apartment.HasAirConditioning,
            apartment.HasDishwasher,
            apartment.IsPetFriendly,
            apartment.HasHomeOfficeSpace,
            apartment.HasLargeKitchen,
            apartment.HasView,
            apartment.IsFurnished,

            apartment.ApartmentStyle,
            apartment.NoiseLevel,
            apartment.Sunlight,

            apartment.MetroDistanceMinutes,
            apartment.GymDistanceMinutes,
            apartment.ParkDistanceMinutes,
            apartment.SchoolDistanceMinutes,
            apartment.KindergartenDistanceMinutes,
            apartment.UniversityDistanceMinutes,
            apartment.GroceryDistanceMinutes,
            apartment.PharmacyDistanceMinutes,
            apartment.CafeDistanceMinutes,
            apartment.EvChargerDistanceMinutes,
            apartment.PetStoreDistanceMinutes,
            apartment.VeterinaryDistanceMinutes,
            apartment.BusStopDistanceMinutes,
            apartment.PlaygroundDistanceMinutes,
            apartment.RestaurantDistanceMinutes,
            apartment.EntertainmentDistanceMinutes,
            apartment.NearbyPlaceNames,
            // Saved walks to listed universities and the centre (Velven Match, listing page).
            apartment.DestinationWalkingMinutes,
            apartment.WalkingRoutesStatus
        };
    }

    private async Task<List<string>> UploadImagesAsync(
        IReadOnlyList<IFormFile> images,
        CancellationToken cancellationToken)
    {
        var uploads = images
            .Where(image => image.Length > 0)
            .ToList();

        if (uploads.Count > 15)
        {
            throw new Website_API.Services.UserInputException(
                "A maximum of 15 apartment images can be uploaded.");
        }

        var paths = new string?[uploads.Count];

        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, uploads.Count),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = 4,
                    CancellationToken = cancellationToken
                },
                async (index, token) =>
                {
                    paths[index] =
                        await _storageService.UploadImageAsync(
                            uploads[index],
                            cancellationToken: token);
                });
        }
        catch
        {
            await CleanupUploadPathsAsync(paths.Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => path!));

            throw;
        }

        return paths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .ToList();
    }
    private ObjectResult PhotoUploadFailure(StorageUploadException exception)
    {
        _logger.LogError(exception, "Apartment photo upload failed; transient: {Transient}, HTTP {Status}", exception.IsTransient, exception.StatusCode);
        return StatusCode(exception.IsTransient ? 503 : 502, new {
            code = exception.IsTransient ? "PHOTO_UPLOAD_UNAVAILABLE" : "PHOTO_UPLOAD_FAILED",
            message = exception.IsTransient
                ? "Photo uploads are temporarily unavailable. Your form is unchanged. Please try publishing again shortly."
                : "Photos could not be uploaded. Please try again or contact support."
        });
    }
    private async Task CleanupUploadPathsAsync(IEnumerable<string> paths)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var path in paths)
        {
            if (deadline.IsCancellationRequested) break;
            try { await _storageService.DeleteImageAsync(path, deadline.Token); }
            catch (Exception exception) { _logger.LogWarning(exception, "Could not clean up uploaded image {ObjectPath}", path); }
        }
    }
}
