using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Website_API.Data;
using Website_API.Models;

namespace Website_API.Services;

/// <summary>
/// Listings whose walking routes must be (re)calculated: added when a listing is created or
/// its location changes, and by an administrator's retry. Nothing else adds to it, so
/// Velven Match and page views never cause Google requests.
/// </summary>
public sealed class WalkingRouteQueue
{
    private readonly Channel<int> _channel = Channel.CreateUnbounded<int>(new UnboundedChannelOptions { SingleReader = true });
    private readonly HashSet<int> _waiting = [];

    /// <summary>Adds a listing unless it is already waiting (a second click never measures it twice).</summary>
    public void Enqueue(int apartmentId)
    {
        lock (_waiting)
        {
            if (!_waiting.Add(apartmentId)) return;
        }
        _channel.Writer.TryWrite(apartmentId);
    }

    /// <summary>The worker took the listing: it may be queued again from now on.</summary>
    public void Taken(int apartmentId)
    {
        lock (_waiting) _waiting.Remove(apartmentId);
    }

    public ChannelReader<int> Reader => _channel.Reader;
}

/// <summary>Works through <see cref="WalkingRouteQueue"/> one listing at a time.</summary>
public sealed class WalkingRouteWorker : BackgroundService
{
    private readonly WalkingRouteQueue _queue;
    private readonly ApartmentMatchQueue _matches;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<WalkingRouteWorker> _logger;

    public WalkingRouteWorker(WalkingRouteQueue queue, ApartmentMatchQueue matches, IServiceScopeFactory scopes, ILogger<WalkingRouteWorker> logger)
    {
        _queue = queue;
        _matches = matches;
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Pinless old listings get a saved pin once (a few Geocoding requests; nothing to do
        // on later starts once every listing has a pin).
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken); // let migrations finish
            using var scope = _scopes.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<ApartmentWalkingRouteService>();
            foreach (var id in await service.SaveMissingPinsAsync(stoppingToken)) _queue.Enqueue(id);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Pin backfill failed.");
        }

        _ = DailyRetryLoopAsync(stoppingToken);

        await foreach (var apartmentId in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            _queue.Taken(apartmentId);
            // Google's daily quota is used up: the listing stays as it is ("Pending" / "Partial") and
            // the daily retry measures it after the quota resets. No request is sent meanwhile.
            if (DateTime.UtcNow < ApartmentWalkingRouteService.QuotaPausedUntil) continue;
            try
            {
                using var scope = _scopes.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<ApartmentWalkingRouteService>();
                await service.CalculateAsync(apartmentId, stoppingToken);
                // Saved Velven Match searches are re-checked with the new walking times.
                _matches.Enqueue(apartmentId);
                // About 15 Places searches per listing: a pause keeps a bulk recalculation under
                // Google's per-minute limit (it returned 429 when listings ran back to back).
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // The listing keeps its "Pending"/"Failed" status; the daily retry tries again.
                _logger.LogError(exception, "Walking routes failed for apartment {ApartmentId}.", apartmentId);
            }
        }
    }

    /// <summary>Listings retried per day, leaving most of the daily quota for new uploads.</summary>
    public const int DailyRetryLimit = 5;

    /// <summary>
    /// Once a day, after Google's daily quota resets (midnight Pacific, 08:00 UTC), listings on the
    /// website whose walks are unfinished (waiting, partial or failed) are queued again, a few at a
    /// time. A retry only asks Google for the missing parts, so this costs a handful of requests.
    /// </summary>
    private async Task DailyRetryLoopAsync(CancellationToken stoppingToken)
    {
        var lastRun = DateOnly.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                if (now.Hour >= 8 && DateOnly.FromDateTime(now) != lastRun && now >= ApartmentWalkingRouteService.QuotaPausedUntil)
                {
                    lastRun = DateOnly.FromDateTime(now);
                    using var scope = _scopes.CreateScope();
                    var service = scope.ServiceProvider.GetRequiredService<ApartmentWalkingRouteService>();
                    var ids = await service.UnfinishedListingsAsync(DailyRetryLimit, stoppingToken);
                    foreach (var id in ids) _queue.Enqueue(id);
                    if (ids.Count > 0) _logger.LogInformation("Walking routes: daily retry queued {Count} listing(s).", ids.Count);
                }
                await Task.Delay(TimeSpan.FromMinutes(30), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Walking routes daily retry failed.");
                try { await Task.Delay(TimeSpan.FromMinutes(30), stoppingToken); } catch (OperationCanceledException) { return; }
            }
        }
    }
}

/// <summary>
/// Calculates and saves the walking routes of one listing (Google Places to find the nearest
/// places, one Google Routes matrix request for the walks). No straight-line estimates: a
/// destination Google cannot route to is saved as NoRoute, and a failed request as Failed.
/// </summary>
public sealed class ApartmentWalkingRouteService
{
    private const string PlacesNearbyUrl = "https://places.googleapis.com/v1/places:searchNearby";
    private const string RouteMatrixUrl = "https://routes.googleapis.com/distanceMatrix/v2:computeRouteMatrix";
    private const string GeocodingUrl = "https://maps.googleapis.com/maps/api/geocode/json";

    /// <summary>Walks longer than this also get a driving time (shown on out-of-town homes).</summary>
    private const int MaxWalkMinutes = 20;

    /// <summary>
    /// Universities measured per listing: only campuses within this straight-line distance (about an
    /// hour's walk). Velven Match gives university points only up to an 18-minute walk, so farther
    /// campuses cost Google requests for nothing (30 walks per listing before, about 11 now).
    /// </summary>
    public const double MaxUniversityKm = 4;

    /// <summary>
    /// Set when Google says the daily quota (set in Google Cloud) is used up: no request is sent
    /// until it resets (midnight Pacific, about 08:00 UTC).
    /// </summary>
    public static DateTime QuotaPausedUntil { get; set; } = DateTime.MinValue;

    private static DateTime NextQuotaReset(DateTime utcNow)
    {
        var reset = utcNow.Date.AddHours(8).AddMinutes(5);
        return utcNow < reset ? reset : reset.AddDays(1);
    }

    /// <summary>Listings on the website whose walks are unfinished, oldest first.</summary>
    public async Task<List<int>> UnfinishedListingsAsync(int limit, CancellationToken cancellationToken) =>
        await _context.Apartments
            .Where(item => item.IsApproved &&
                           (item.Description == null || (!item.Description.Contains("Source: https://www.myhome.ge/") &&
                                                         !item.Description.Contains("Source: https://home.ss.ge/"))) &&
                           (item.WalkingRoutesStatus == WalkingRouteStatus.Pending ||
                            item.WalkingRoutesStatus == WalkingRouteStatus.Partial ||
                            item.WalkingRoutesStatus == WalkingRouteStatus.Failed))
            .OrderBy(item => item.WalkingRoutesCalculatedAt ?? DateTime.MinValue)
            .ThenBy(item => item.Id)
            .Select(item => item.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);

    private readonly AppDbContext _context;
    private readonly HttpClient _http;
    private readonly ILogger<ApartmentWalkingRouteService> _logger;
    private readonly string? _apiKey;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public ApartmentWalkingRouteService(AppDbContext context, HttpClient http, IConfiguration configuration, ILogger<ApartmentWalkingRouteService> logger)
    {
        _context = context;
        _http = http;
        _logger = logger;
        _apiKey = configuration["GoogleMaps:ApiKey"];
    }

    /// <summary>Nearest-place categories, keyed by the Apartment minutes field they fill.</summary>
    private static readonly (string Key, string Category, string[] Types)[] Categories =
    [
        ("metroDistanceMinutes", "metro", ["subway_station"]),
        ("groceryDistanceMinutes", "supermarket", ["supermarket"]),
        ("pharmacyDistanceMinutes", "pharmacy", ["pharmacy"]),
        ("gymDistanceMinutes", "gym", ["gym", "fitness_center"]),
        ("parkDistanceMinutes", "park", ["park"]),
        ("cafeDistanceMinutes", "cafe", ["cafe"]),
        ("schoolDistanceMinutes", "school", ["school"]),
        ("kindergartenDistanceMinutes", "kindergarten", ["preschool"]),
        ("evChargerDistanceMinutes", "ev_charger", ["electric_vehicle_charging_station"]),
        ("petStoreDistanceMinutes", "pet_store", ["pet_store"]),
        ("veterinaryDistanceMinutes", "veterinary", ["veterinary_care"]),
        ("busStopDistanceMinutes", "bus_stop", ["bus_stop"]),
        ("playgroundDistanceMinutes", "playground", ["playground"]),
        ("restaurantDistanceMinutes", "restaurant", ["restaurant"]),
        // Places to go out: their mean walk is the listing's EntertainmentDistanceMinutes.
        ("entertainment:bar", "entertainment", ["bar"]),
        ("entertainment:night_club", "entertainment", ["night_club"]),
        ("entertainment:movie_theater", "entertainment", ["movie_theater"]),
    ];

    /// <summary>The location a listing is measured from: its map pin, else its address.</summary>
    public static string? OriginKey(Apartment apartment)
    {
        var lat = apartment.PropertyLatitude ?? apartment.Latitude;
        var lng = apartment.PropertyLongitude ?? apartment.Longitude;
        if (lat is double la && lng is double ln)
            return string.Create(CultureInfo.InvariantCulture, $"{la:0.000000},{ln:0.000000}");
        var address = string.Join(", ", new[] { apartment.Street, apartment.BuildingNumber, apartment.Address, apartment.District, apartment.City }
            .Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part!.Trim()));
        return address.Length == 0 ? null : "address:" + (address.Length > 290 ? address[..290] : address).ToLowerInvariant();
    }

    /// <summary>
    /// Marks a listing for (re)calculation when it is new or its location changed. Returns true
    /// when the caller should enqueue it. Old minutes are cleared: they belong to the old place.
    /// </summary>
    /// <param name="previousOrigin">Edits: <see cref="OriginKey"/> before the edit was applied. New listings: null.</param>
    public static bool MarkIfLocationChanged(Apartment apartment, string? previousOrigin = null)
    {
        var key = OriginKey(apartment);
        var isNew = apartment.Id == 0;
        if (!isNew && key == previousOrigin)
        {
            // Price, text, photos, rooms...: same place, so the saved walks stay as they are.
            // Listings measured before routes were stored just remember where they are now.
            apartment.WalkingRoutesOriginKey ??= key;
            return false;
        }
        apartment.WalkingRoutesOriginKey = key;
        apartment.WalkingRoutesStatus = WalkingRouteStatus.Pending;
        apartment.WalkingRoutesError = null;
        ClearSavedMinutes(apartment);
        return true;
    }

    private static void ClearSavedMinutes(Apartment apartment)
    {
        apartment.MetroDistanceMinutes = null;
        apartment.GroceryDistanceMinutes = null;
        apartment.PharmacyDistanceMinutes = null;
        apartment.GymDistanceMinutes = null;
        apartment.ParkDistanceMinutes = null;
        apartment.CafeDistanceMinutes = null;
        apartment.SchoolDistanceMinutes = null;
        apartment.KindergartenDistanceMinutes = null;
        apartment.EvChargerDistanceMinutes = null;
        apartment.PetStoreDistanceMinutes = null;
        apartment.VeterinaryDistanceMinutes = null;
        apartment.BusStopDistanceMinutes = null;
        apartment.PlaygroundDistanceMinutes = null;
        apartment.RestaurantDistanceMinutes = null;
        apartment.EntertainmentDistanceMinutes = null;
        apartment.UniversityDistanceMinutes = null;
        apartment.NearbyPlaceNames = null;
        apartment.DestinationWalkingMinutes = null;
    }

    public async Task CalculateAsync(int apartmentId, CancellationToken cancellationToken)
    {
        var apartment = await _context.Apartments.FirstOrDefaultAsync(item => item.Id == apartmentId, cancellationToken);
        if (apartment is null) return; // deleted meanwhile; its rows went with it

        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            await FinishAsync(apartment, WalkingRouteStatus.Failed, "GoogleMaps:ApiKey is not configured.", cancellationToken);
            return;
        }

        var lat = apartment.PropertyLatitude ?? apartment.Latitude;
        var lng = apartment.PropertyLongitude ?? apartment.Longitude;
        if (lat is null || lng is null)
        {
            // Pinless listing: find it from its address once, here at upload time.
            var point = await GeocodeAsync(apartment, cancellationToken);
            if (point is null)
            {
                await FinishAsync(apartment, WalkingRouteStatus.NoLocation, "No map pin and the address could not be found.", cancellationToken);
                return;
            }
            // Saved as the listing's map pin, so no browser ever looks the address up again.
            (lat, lng) = point.Value;
            apartment.PropertyLatitude = lat;
            apartment.PropertyLongitude = lng;
            apartment.WalkingRoutesOriginKey = OriginKey(apartment);
        }
        var origin = new Point(lat.Value, lng.Value);
        var now = DateTime.UtcNow;
        var failures = new List<string>();

        // What is already saved for this location is reused, so a retry only asks Google for what is
        // missing or failed: a place found earlier is not searched again, a walk measured earlier is
        // not measured again, and "nothing nearby" is a real answer. (Before, one failed search made
        // the next run repeat all ~17 searches and the whole matrix.) A listing that moves has its
        // rows deleted first (ApartmentsController), so this never reuses another location's walks.
        var existing = await _context.ApartmentWalkingRoutes.Where(r => r.ApartmentId == apartment.Id).ToListAsync(cancellationToken);
        var byKey = existing.ToDictionary(r => r.DestinationKey, StringComparer.Ordinal);
        var settledKeys = new HashSet<string>(StringComparer.Ordinal); // walk known (or none possible)
        var reusedNotFound = new HashSet<string>(StringComparer.Ordinal);

        // 1. Destinations: the nearest place of each category, every listed university, the centre.
        var destinations = new List<Destination>();
        var notFound = new List<(string Key, string Category)>();
        foreach (var (key, category, types) in Categories)
        {
            if (byKey.TryGetValue(key, out var saved))
            {
                if (saved.Status == WalkingRouteStatus.NotFound)
                {
                    reusedNotFound.Add(key);
                    continue;
                }
                if (PlaceKnown(saved))
                {
                    destinations.Add(new Destination(key, category, saved.DestinationName, new Point(saved.DestinationLatitude!.Value, saved.DestinationLongitude!.Value)));
                    if (WalkSettled(saved)) settledKeys.Add(key);
                    continue;
                }
            }
            try
            {
                var place = await FindNearestAsync(origin, types, category, cancellationToken);
                if (place is null) notFound.Add((key, category));
                else destinations.Add(new Destination(key, category, place.Value.Name, place.Value.Location));
            }
            catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                failures.Add($"{category}: {exception.Message}");
                notFound.Add((key, category));
            }
        }
        foreach (var university in UniversityDestinations.All)
        {
            if (StraightLineKm(origin, new Point(university.Latitude, university.Longitude)) > MaxUniversityKm) continue;
            var key = "university:" + university.Id;
            destinations.Add(new Destination(key, "university", university.Name, new Point(university.Latitude, university.Longitude)));
            if (byKey.TryGetValue(key, out var saved) && WalkSettled(saved)) settledKeys.Add(key);
        }

        // 2. One matrix request for the walks not measured yet.
        var toWalk = destinations.Select((destination, index) => (destination, index))
            .Where(item => !settledKeys.Contains(item.destination.Key))
            .Select(item => item.index)
            .ToList();
        var walks = new Dictionary<int, MatrixCell>(); // keyed by index in destinations
        var walksFailed = false;
        if (toWalk.Count > 0)
        {
            try
            {
                var cells = await RouteMatrixAsync(origin, toWalk.Select(i => destinations[i].Location).ToList(), "WALK", cancellationToken);
                if (cells is null) throw new HttpRequestException("Google Routes returned no result.");
                foreach (var (position, cell) in cells) walks[toWalk[position]] = cell;
            }
            catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                walksFailed = true;
                failures.Add("routes: " + exception.Message);
            }
        }

        // 3. Driving times for long new walks to nearby-place categories (houses: every category).
        var house = Regex.IsMatch(apartment.Description ?? "", @"Type:\s*(Private house|Country house)", RegexOptions.IgnoreCase);
        var driveIndexes = walksFailed ? [] : toWalk
            .Where(index => destinations[index].Category is not ("university" or "entertainment" or "bus_stop" or "playground" or "restaurant"))
            .Where(index => house || !walks.TryGetValue(index, out var walk) || walk.Minutes is null || walk.Minutes > MaxWalkMinutes)
            .ToList();
        var drives = new Dictionary<int, int>();
        if (driveIndexes.Count > 0)
        {
            try
            {
                var driveCells = await RouteMatrixAsync(origin, driveIndexes.Select(i => destinations[i].Location).ToList(), "DRIVE", cancellationToken);
                if (driveCells is not null)
                    foreach (var (position, cell) in driveCells)
                        if (cell.Minutes is int minutes) drives[driveIndexes[position]] = minutes;
            }
            catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                failures.Add("driving: " + exception.Message);
            }
        }

        // 4. Save: one row per destination, updated in place. Reused rows stay as they are.
        var seen = new HashSet<string>(settledKeys.Concat(reusedNotFound), StringComparer.Ordinal);
        ApartmentWalkingRoute Row(string key, string category)
        {
            seen.Add(key);
            if (!byKey.TryGetValue(key, out var row))
            {
                row = new ApartmentWalkingRoute { ApartmentId = apartment.Id, DestinationKey = key };
                _context.ApartmentWalkingRoutes.Add(row);
                byKey[key] = row;
            }
            row.Category = category;
            row.CalculatedAt = now;
            return row;
        }

        foreach (var index in toWalk)
        {
            var destination = destinations[index];
            var row = Row(destination.Key, destination.Category);
            // The place is kept even when its walk failed, so the retry does not search for it again.
            row.DestinationName = Trim(destination.Name, 200);
            row.DestinationLatitude = destination.Location.Latitude;
            row.DestinationLongitude = destination.Location.Longitude;
            walks.TryGetValue(index, out var walk);
            row.DurationSeconds = walk?.Seconds;
            row.DurationMinutes = walk?.Minutes;
            row.DistanceMeters = walk?.Meters;
            row.DrivingMinutes = drives.TryGetValue(index, out var drive) ? drive : null;
            row.Status = walksFailed ? WalkingRouteStatus.Failed
                : walk?.Minutes is not null ? WalkingRouteStatus.Completed : WalkingRouteStatus.NoRoute;
        }
        foreach (var (key, category) in notFound)
        {
            var row = Row(key, category);
            row.DestinationName = null;
            row.DestinationLatitude = row.DestinationLongitude = null;
            row.DurationSeconds = row.DurationMinutes = row.DistanceMeters = row.DrivingMinutes = null;
            row.Status = failures.Any(f => f.StartsWith(category + ":", StringComparison.Ordinal)) ? WalkingRouteStatus.Failed : WalkingRouteStatus.NotFound;
        }
        // Destinations no longer measured (e.g. a university removed from the list).
        _context.ApartmentWalkingRoutes.RemoveRange(existing.Where(r => !seen.Contains(r.DestinationKey)));

        ApplyToListing(apartment, byKey.Values.Where(r => seen.Contains(r.DestinationKey)));
        var status = failures.Count == 0 ? WalkingRouteStatus.Completed
            : walksFailed && settledKeys.Count == 0 ? WalkingRouteStatus.Failed
            : WalkingRouteStatus.Partial;
        await FinishAsync(apartment, status,
            failures.Count == 0 ? null : Trim(string.Join("; ", failures)), cancellationToken);
    }

    /// <summary>Copies the saved routes to the listing's minutes fields, place names and Match cache.</summary>
    public static void ApplyToListing(Apartment apartment, IEnumerable<ApartmentWalkingRoute> routes)
    {
        var list = routes.ToList();
        var names = new Dictionary<string, string>();
        foreach (var (key, value) in NearbyPlaceNamesJson.Read(apartment.NearbyPlaceNames))
        {
            var category = key.StartsWith("drive:", StringComparison.Ordinal) ? key[6..] : key;
            if (list.Any(r => r.DestinationKey == category && r.Status == WalkingRouteStatus.Failed)) names[key] = value;
        }
        var fixedMinutes = new SortedDictionary<string, int>(StringComparer.Ordinal);
        // Completed: the new walk. Failed (Google refused the request, e.g. rate limit): keep the
        // value the listing already had. NotFound / NoRoute: there really is no such walk.
        int? Minutes(string key, int? current = null)
        {
            if (list.Any(r => r.DestinationKey == key && r.Status == WalkingRouteStatus.Failed)) return current;
            var row = list.FirstOrDefault(r => r.DestinationKey == key && r.Status == WalkingRouteStatus.Completed);
            if (row is null) return null;
            if (!string.IsNullOrWhiteSpace(row.DestinationName)) names[key] = row.DestinationName!;
            if (row.DrivingMinutes is int drive) names["drive:" + key] = drive.ToString(CultureInfo.InvariantCulture);
            return row.DurationMinutes;
        }
        apartment.MetroDistanceMinutes = Minutes("metroDistanceMinutes", apartment.MetroDistanceMinutes);
        apartment.GroceryDistanceMinutes = Minutes("groceryDistanceMinutes", apartment.GroceryDistanceMinutes);
        apartment.PharmacyDistanceMinutes = Minutes("pharmacyDistanceMinutes", apartment.PharmacyDistanceMinutes);
        apartment.GymDistanceMinutes = Minutes("gymDistanceMinutes", apartment.GymDistanceMinutes);
        apartment.ParkDistanceMinutes = Minutes("parkDistanceMinutes", apartment.ParkDistanceMinutes);
        apartment.CafeDistanceMinutes = Minutes("cafeDistanceMinutes", apartment.CafeDistanceMinutes);
        apartment.SchoolDistanceMinutes = Minutes("schoolDistanceMinutes", apartment.SchoolDistanceMinutes);
        apartment.KindergartenDistanceMinutes = Minutes("kindergartenDistanceMinutes", apartment.KindergartenDistanceMinutes);
        apartment.EvChargerDistanceMinutes = Minutes("evChargerDistanceMinutes", apartment.EvChargerDistanceMinutes);
        apartment.PetStoreDistanceMinutes = Minutes("petStoreDistanceMinutes", apartment.PetStoreDistanceMinutes);
        apartment.VeterinaryDistanceMinutes = Minutes("veterinaryDistanceMinutes", apartment.VeterinaryDistanceMinutes);
        apartment.BusStopDistanceMinutes = Minutes("busStopDistanceMinutes", apartment.BusStopDistanceMinutes);
        apartment.PlaygroundDistanceMinutes = Minutes("playgroundDistanceMinutes", apartment.PlaygroundDistanceMinutes);
        apartment.RestaurantDistanceMinutes = Minutes("restaurantDistanceMinutes", apartment.RestaurantDistanceMinutes);

        // Places to go out: the arithmetic mean of the walks that exist (same rule as everyday services).
        var outings = list
            .Where(r => r.Category == "entertainment" && r.Status == WalkingRouteStatus.Completed && r.DurationMinutes is not null)
            .Select(r => r.DurationMinutes!.Value)
            .ToList();
        apartment.EntertainmentDistanceMinutes = outings.Count == 0 ? null : (int)Math.Round(outings.Average());

        foreach (var row in list.Where(r => r.Status == WalkingRouteStatus.Completed && r.DurationMinutes is not null))
            if (row.Category == "university") fixedMinutes[row.DestinationKey] = row.DurationMinutes!.Value;

        // "Nearest university": the closest walk among the listed universities.
        var nearestUniversity = list
            .Where(r => r.Category == "university" && r.Status == WalkingRouteStatus.Completed && r.DurationMinutes is not null)
            .OrderBy(r => r.DurationSeconds ?? int.MaxValue)
            .FirstOrDefault();
        apartment.UniversityDistanceMinutes = nearestUniversity?.DurationMinutes;
        if (nearestUniversity?.DestinationName is string universityName) names["universityDistanceMinutes"] = universityName;

        apartment.NearbyPlaceNames = NearbyPlaceNamesJson.Write(names);
        apartment.DestinationWalkingMinutes = fixedMinutes.Count == 0 ? null : JsonSerializer.Serialize(fixedMinutes);
    }

    private async Task FinishAsync(Apartment apartment, string status, string? error, CancellationToken cancellationToken)
    {
        apartment.WalkingRoutesStatus = status;
        apartment.WalkingRoutesError = error;
        apartment.WalkingRoutesCalculatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Walking routes for apartment {ApartmentId}: {Status} {Error}", apartment.Id, status, error);
    }

    private static string Trim(string? text, int max = 500) =>
        string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max];

    /// <summary>
    /// One-time backfill: listings uploaded before the map pin step have only an address, so
    /// every visitor's browser geocoded it. Each is geocoded once here and the point is saved
    /// as its map pin. Returns the listings that still need walking routes (never completed).
    /// Listings already measured keep their minutes: they were measured from this same point.
    /// </summary>
    public async Task<List<int>> SaveMissingPinsAsync(CancellationToken cancellationToken)
    {
        var toMeasure = new List<int>();
        if (string.IsNullOrWhiteSpace(_apiKey)) return toMeasure;
        // Listings on the website (as ApartmentCatalogue.Published): approved, and not the hidden
        // copies imported from myhome.ge / ss.ge (written with Contains so it also runs in tests).
        var pinless = await _context.Apartments
            .Where(item => item.IsApproved &&
                           (item.Description == null || (!item.Description.Contains("Source: https://www.myhome.ge/") &&
                                                         !item.Description.Contains("Source: https://home.ss.ge/"))) &&
                           (item.PropertyLatitude == null || item.PropertyLongitude == null) &&
                           (item.Latitude == null || item.Longitude == null))
            .OrderBy(item => item.Id)
            .ToListAsync(cancellationToken);
        int saved = 0, notFound = 0;
        foreach (var apartment in pinless)
        {
            var point = await GeocodeAsync(apartment, cancellationToken);
            if (point is null)
            {
                notFound++;
                _logger.LogWarning("Pin backfill: address of apartment {ApartmentId} not found.", apartment.Id);
                continue;
            }
            apartment.PropertyLatitude = point.Value.Item1;
            apartment.PropertyLongitude = point.Value.Item2;
            apartment.WalkingRoutesOriginKey = OriginKey(apartment);
            await _context.SaveChangesAsync(cancellationToken);
            saved++;
            _logger.LogInformation("Pin backfill: apartment {ApartmentId} pinned at {Lat},{Lng}.",
                apartment.Id, point.Value.Item1, point.Value.Item2);
            if (apartment.WalkingRoutesStatus != WalkingRouteStatus.Completed) toMeasure.Add(apartment.Id);
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }
        if (pinless.Count > 0)
            _logger.LogInformation("Pin backfill: {Saved} pinned, {NotFound} not found, {Queued} queued for walking routes.",
                saved, notFound, toMeasure.Count);
        return toMeasure;
    }

    // ---------- Google requests ----------

    private async Task<(double, double)?> GeocodeAsync(Apartment apartment, CancellationToken cancellationToken)
    {
        var parts = new[] { apartment.Street, apartment.BuildingNumber, apartment.Address, apartment.District, apartment.City ?? "Tbilisi", "Georgia" }
            .Where(part => !string.IsNullOrWhiteSpace(part)).Distinct(StringComparer.OrdinalIgnoreCase);
        var address = string.Join(", ", parts);
        if (address.Length == 0) return null;
        // Tbilisi listings: look only inside Tbilisi ("Chitadze 9" also exists near Chiatura).
        var url = $"{GeocodingUrl}?address={Uri.EscapeDataString(address)}&region=ge&components=country:GE" +
            $"&bounds=41.6,44.6|41.86,45.05&key={Uri.EscapeDataString(_apiKey!)}";
        using var response = await _http.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var status = document.RootElement.GetProperty("status").GetString();
        if (status != "OK")
        {
            var reason = document.RootElement.TryGetProperty("error_message", out var message) ? message.GetString() : null;
            _logger.LogWarning("Geocoding apartment {ApartmentId} returned {Status} {Reason} for {Address}.", apartment.Id, status, reason, address);
            return null;
        }
        var location = document.RootElement.GetProperty("results")[0].GetProperty("geometry").GetProperty("location");
        var lat = location.GetProperty("lat").GetDouble();
        var lng = location.GetProperty("lng").GetDouble();
        var tbilisi = string.IsNullOrWhiteSpace(apartment.City) || Regex.IsMatch(apartment.City, "tbilisi|თბილისი", RegexOptions.IgnoreCase);
        if (tbilisi && (lat < 41.6 || lat > 41.86 || lng < 44.6 || lng > 45.05)) return null;
        return (lat, lng);
    }

    private static readonly Regex NotARealPark = new(
        @"view\s*-?\s*point|viewpoint|panoram|junction|triangle|roundabout|crossroad|intersection|parking|" +
        @"გადასახედ|სანახავი წერტილ|გზაჯვარედ|სამკუთხედ|წრიული|ავტოსადგომ|смотров|перекр[её]ст|развязк|треугольн|парковк",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Sends a Google request, waiting and retrying on a rate limit (429) or a server error (5xx):
    /// 2 s, 6 s, then 20 s (or Google's Retry-After). The caller gets the last response.
    /// </summary>
    private async Task<HttpResponseMessage> SendWithRetryAsync(Func<HttpRequestMessage> build, CancellationToken cancellationToken)
    {
        var waits = new[] { 2, 6, 20 };
        for (var attempt = 0; ; attempt++)
        {
            using var request = build();
            if (DateTime.UtcNow < QuotaPausedUntil) throw new DailyQuotaExceededException();
            var response = await _http.SendAsync(request, cancellationToken);
            if ((int)response.StatusCode == 429)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                // "Quota exceeded ... limit 'SearchNearby requests per day'": the daily cap set in
                // Google Cloud. Waiting seconds will not help; stop until it resets.
                if (body.Contains("per day", StringComparison.OrdinalIgnoreCase) || body.Contains("PerDay", StringComparison.Ordinal))
                {
                    response.Dispose();
                    QuotaPausedUntil = NextQuotaReset(DateTime.UtcNow);
                    _logger.LogWarning("Google daily quota reached; walking routes paused until {Until:u}.", QuotaPausedUntil);
                    throw new DailyQuotaExceededException();
                }
            }
            var retry = (int)response.StatusCode == 429 || (int)response.StatusCode >= 500;
            if (!retry || attempt >= waits.Length) return response;
            var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(waits[attempt]);
            response.Dispose();
            await Task.Delay(wait, cancellationToken);
        }
    }

    private async Task<(string? Name, Point Location)?> FindNearestAsync(Point origin, string[] types, string category, CancellationToken cancellationToken)
    {
        foreach (var radius in new[] { 5000.0, 20000.0 })
        {
            var cafe = category == "cafe";
            var body = new
            {
                includedPrimaryTypes = types,
                maxResultCount = 20,
                rankPreference = "DISTANCE",
                locationRestriction = new { circle = new { center = new { latitude = origin.Latitude, longitude = origin.Longitude }, radius } },
            };
            using var response = await SendWithRetryAsync(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, PlacesNearbyUrl) { Content = JsonContent.Create(body, options: Json) };
                request.Headers.Add("X-Goog-Api-Key", _apiKey);
                // Rating fields make a search "Nearby Search Enterprise" (dearer, 1,000 free a month
                // instead of 5,000): asked for only where they are used, the café search.
                request.Headers.Add("X-Goog-FieldMask", cafe
                    ? "places.displayName,places.location,places.rating,places.userRatingCount"
                    : "places.displayName,places.location");
                return request;
            }, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Places {Category} returned {Status}: {Body}", category, (int)response.StatusCode, Trim(text, 300));
                throw new HttpRequestException($"Places {(int)response.StatusCode}");
            }
            var places = JsonSerializer.Deserialize<PlacesResponse>(text, Json)?.Places ?? [];
            var place = places
                .Where(p => p.Location is not null)
                // Google also types viewpoints and road junctions as "park".
                .Where(p => category != "park" || !NotARealPark.IsMatch(p.DisplayName?.Text ?? ""))
                // Cafés: the nearest well-reviewed one.
                .FirstOrDefault(p => !cafe || (p.Rating ?? 0) >= 4.7 && (p.UserRatingCount ?? 0) >= 100);
            if (place?.Location is { } location)
                return (place.DisplayName?.Text, new Point(location.Latitude, location.Longitude));
        }
        return null;
    }

    /// <summary>Walking or driving routes from one origin to many destinations, keyed by destination index.</summary>
    private async Task<Dictionary<int, MatrixCell>?> RouteMatrixAsync(Point origin, List<Point> destinations, string mode, CancellationToken cancellationToken)
    {
        object Waypoint(Point point) => new { waypoint = new { location = new { latLng = new { latitude = point.Latitude, longitude = point.Longitude } } } };
        var body = new
        {
            origins = new[] { Waypoint(origin) },
            destinations = destinations.Select(Waypoint).ToArray(),
            travelMode = mode,
        };
        using var response = await SendWithRetryAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, RouteMatrixUrl) { Content = JsonContent.Create(body, options: Json) };
            request.Headers.Add("X-Goog-Api-Key", _apiKey);
            request.Headers.Add("X-Goog-FieldMask", "originIndex,destinationIndex,status,condition,distanceMeters,duration");
            return request;
        }, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("Route matrix {Mode} returned {Status}: {Body}", mode, (int)response.StatusCode, Trim(text, 300));
            throw new HttpRequestException($"Routes {(int)response.StatusCode}");
        }
        var cells = JsonSerializer.Deserialize<List<MatrixElement>>(text, Json) ?? [];
        var result = new Dictionary<int, MatrixCell>();
        foreach (var cell in cells)
        {
            if (cell.DestinationIndex is not int index) continue;
            var ok = (cell.Status?.Code ?? 0) == 0 && cell.Condition == "ROUTE_EXISTS";
            var seconds = ok ? ParseSeconds(cell.Duration) : null;
            result[index] = new MatrixCell(
                seconds,
                seconds is int s ? Math.Max(1, (int)Math.Round(s / 60.0)) : null,
                ok ? cell.DistanceMeters : null);
        }
        return result;
    }

    private static int? ParseSeconds(string? duration) =>
        duration is not null && double.TryParse(duration.TrimEnd('s'), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            ? (int)Math.Round(seconds)
            : null;

    private readonly record struct Point(double Latitude, double Longitude);
    private sealed record Destination(string Key, string Category, string? Name, Point Location);

    private static double StraightLineKm(Point a, Point b)
    {
        static double Rad(double degrees) => degrees * Math.PI / 180;
        var h = Math.Pow(Math.Sin(Rad(b.Latitude - a.Latitude) / 2), 2) +
                Math.Cos(Rad(a.Latitude)) * Math.Cos(Rad(b.Latitude)) * Math.Pow(Math.Sin(Rad(b.Longitude - a.Longitude) / 2), 2);
        return 2 * 6371 * Math.Asin(Math.Sqrt(h));
    }

    /// <summary>The saved row knows where the place is (it was found earlier).</summary>
    private static bool PlaceKnown(ApartmentWalkingRoute row) => row.DestinationLatitude is not null && row.DestinationLongitude is not null;

    /// <summary>The walk to this place is known: measured, or Google said there is no walking route.</summary>
    private static bool WalkSettled(ApartmentWalkingRoute row) => row.Status is WalkingRouteStatus.Completed or WalkingRouteStatus.NoRoute;
    private sealed record MatrixCell(int? Seconds, int? Minutes, int? Meters);

    private sealed class PlacesResponse
    {
        public List<PlaceItem> Places { get; set; } = [];
    }

    private sealed class PlaceItem
    {
        public LocalizedText? DisplayName { get; set; }
        public LatLng? Location { get; set; }
        public double? Rating { get; set; }
        public int? UserRatingCount { get; set; }
    }

    private sealed class LocalizedText
    {
        public string? Text { get; set; }
    }

    private sealed class LatLng
    {
        public double Latitude { get; set; }
        public double Longitude { get; set; }
    }

    private sealed class MatrixElement
    {
        public int? OriginIndex { get; set; }
        public int? DestinationIndex { get; set; }
        public MatrixStatus? Status { get; set; }
        public string? Condition { get; set; }
        public int? DistanceMeters { get; set; }
        public string? Duration { get; set; }
    }

    private sealed class MatrixStatus
    {
        [JsonPropertyName("code")]
        public int? Code { get; set; }
    }
}

/// <summary>
/// Universities a student can choose in Velven Match (same ids as the website's list), with
/// their main campus checked on Google Maps. Every listing gets a saved walk to each of them.
/// </summary>
/// <summary>Google's daily quota (set in Google Cloud) is used up until it resets.</summary>
public sealed class DailyQuotaExceededException() : HttpRequestException("Google daily quota reached");

public static class UniversityDestinations
{
    public sealed record University(string Id, string Name, double Latitude, double Longitude);

    public static readonly University[] All =
    [
        new("tsu", "Ivane Javakhishvili Tbilisi State University", 41.70998, 44.778),
        new("iliauni", "Ilia State University", 41.71185, 44.74863),
        new("gtu", "Georgian Technical University", 41.72397, 44.77765),
        new("tsmu", "Tbilisi State Medical University", 41.72675, 44.75478),
        new("freeuni", "Free University of Tbilisi", 41.80572, 44.76791),
        new("agruni", "Agricultural University of Georgia", 41.80627, 44.76851),
        new("cu", "Caucasus University", 41.70694, 44.81107),
        new("ug", "University of Georgia", 41.72297, 44.77974),
        new("btu", "Business and Technology University", 41.70657, 44.73867),
        new("ibsu", "International Black Sea University", 41.79822, 44.77281),
        new("gipa", "Georgian Institute of Public Affairs", 41.65472, 44.90189),
        new("gau", "Georgian American University", 41.71779, 44.78491),
        new("ciu", "Caucasus International University", 41.76998, 44.80172),
        new("seu", "Georgian National University SEU", 41.69, 44.82792),
        new("alte", "Alte University", 41.71912, 44.74152),
        new("eu", "European University", 41.79567, 44.80163),
        new("robakidze", "Grigol Robakidze University", 41.79364, 44.77253),
        new("tvildiani", "Tvildiani Medical University", 41.77314, 44.77632),
        new("nvu", "New Vision University", 41.78041, 44.77757),
        new("eeu", "East European University", 41.77958, 44.79923),
        new("sabauni", "Sulkhan-Saba Orbeliani University", 41.72277, 44.74343),
        new("sangu", "St. Andrew the First-Called Georgian University", 41.71092, 44.74143),
        new("sokhumi", "Sokhumi State University", 41.72057, 44.70883),
        new("tafu", "Shota Rustaveli Theatre and Film University", 41.69994, 44.797),
        new("arts", "Tbilisi State Academy of Arts", 41.70144, 44.79291),
        new("conservatoire", "Tbilisi State Conservatoire", 41.69952, 44.79528),
        new("aviation", "Georgian Aviation University", 41.69062, 44.81848),
        new("geomedi", "Geomedi University", 41.67667, 44.82272),
        new("giu", "International University of Georgia", 41.7326, 44.82168),
        new("aghmashenebeli", "David Aghmashenebeli University", 41.71037, 44.7671),
    ];
}
