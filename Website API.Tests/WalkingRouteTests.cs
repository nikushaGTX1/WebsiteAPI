using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Website_API.Data;
using Website_API.Models;
using Website_API.Services;
using Xunit;

namespace Website_API.Tests;

/// <summary>
/// Walking routes are measured only when a listing is created or moves; edits that keep the
/// location never trigger Google, and saved rows are copied to the listing without estimates.
/// </summary>
public class WalkingRouteTests
{
    private static Apartment Listing(int id = 7) => new()
    {
        Id = id,
        PropertyLatitude = 41.7120,
        PropertyLongitude = 44.7490,
        Street = "Chavchavadze Ave",
        District = "Vake",
        City = "Tbilisi",
    };

    [Fact]
    public void NewListingIsMarkedPendingAndOldMinutesAreNotKept()
    {
        var apartment = Listing(id: 0);
        apartment.MetroDistanceMinutes = 3; // sent by an old browser: ignored
        Assert.True(ApartmentWalkingRouteService.MarkIfLocationChanged(apartment));
        Assert.Equal(WalkingRouteStatus.Pending, apartment.WalkingRoutesStatus);
        Assert.Null(apartment.MetroDistanceMinutes);
        Assert.Equal("41.712000,44.749000", apartment.WalkingRoutesOriginKey);
    }

    [Fact]
    public void EditWithoutMovingKeepsSavedWalks()
    {
        var apartment = Listing();
        apartment.WalkingRoutesStatus = WalkingRouteStatus.Completed;
        apartment.MetroDistanceMinutes = 6;
        var before = ApartmentWalkingRouteService.OriginKey(apartment);
        apartment.Price = 1500; // price, text, photos, rooms...
        Assert.False(ApartmentWalkingRouteService.MarkIfLocationChanged(apartment, before));
        Assert.Equal(WalkingRouteStatus.Completed, apartment.WalkingRoutesStatus);
        Assert.Equal(6, apartment.MetroDistanceMinutes);
    }

    [Fact]
    public void MovingThePinRecalculatesAndClearsTheOldPlace()
    {
        var apartment = Listing();
        apartment.WalkingRoutesStatus = WalkingRouteStatus.Completed;
        apartment.MetroDistanceMinutes = 6;
        apartment.DestinationWalkingMinutes = "{\"university:iliauni\":4}";
        var before = ApartmentWalkingRouteService.OriginKey(apartment);
        apartment.PropertyLatitude = 41.7300;
        Assert.True(ApartmentWalkingRouteService.MarkIfLocationChanged(apartment, before));
        Assert.Equal(WalkingRouteStatus.Pending, apartment.WalkingRoutesStatus);
        Assert.Null(apartment.MetroDistanceMinutes);
        Assert.Null(apartment.DestinationWalkingMinutes);
    }

    [Fact]
    public void LegacyListingRemembersItsLocationOnAPlainEdit()
    {
        var apartment = Listing(); // measured in the browser before routes were stored
        apartment.GymDistanceMinutes = 5;
        var before = ApartmentWalkingRouteService.OriginKey(apartment);
        Assert.False(ApartmentWalkingRouteService.MarkIfLocationChanged(apartment, before));
        Assert.Equal(WalkingRouteStatus.NotCalculated, apartment.WalkingRoutesStatus);
        Assert.Equal(before, apartment.WalkingRoutesOriginKey);
        Assert.Equal(5, apartment.GymDistanceMinutes);
    }

    [Fact]
    public void SavedRoutesFillTheListingWithoutEstimates()
    {
        var apartment = Listing();
        ApartmentWalkingRouteService.ApplyToListing(apartment,
        [
            new() { DestinationKey = "metroDistanceMinutes", Category = "metro", DestinationName = "Vake M/S", DurationSeconds = 420, DurationMinutes = 7, Status = WalkingRouteStatus.Completed },
            new() { DestinationKey = "parkDistanceMinutes", Category = "park", Status = WalkingRouteStatus.NoRoute },
            new() { DestinationKey = "gymDistanceMinutes", Category = "gym", Status = WalkingRouteStatus.NotFound },
            new() { DestinationKey = "university:iliauni", Category = "university", DestinationName = "Ilia State University", DurationSeconds = 240, DurationMinutes = 4, Status = WalkingRouteStatus.Completed },
            new() { DestinationKey = "university:gtu", Category = "university", DestinationName = "Georgian Technical University", DurationSeconds = 2400, DurationMinutes = 40, Status = WalkingRouteStatus.Completed },
            new() { DestinationKey = "busStopDistanceMinutes", Category = "bus_stop", DurationSeconds = 120, DurationMinutes = 2, Status = WalkingRouteStatus.Completed },
            new() { DestinationKey = "entertainment:bar", Category = "entertainment", DurationSeconds = 360, DurationMinutes = 6, Status = WalkingRouteStatus.Completed },
            new() { DestinationKey = "entertainment:night_club", Category = "entertainment", DurationSeconds = 840, DurationMinutes = 14, Status = WalkingRouteStatus.Completed },
            new() { DestinationKey = "entertainment:movie_theater", Category = "entertainment", Status = WalkingRouteStatus.NotFound },
        ]);
        Assert.Equal(7, apartment.MetroDistanceMinutes);
        Assert.Null(apartment.ParkDistanceMinutes); // Google found no walk: not invented
        Assert.Null(apartment.GymDistanceMinutes);
        Assert.Equal(4, apartment.UniversityDistanceMinutes); // nearest listed university
        Assert.Contains("\"universityDistanceMinutes\":\"Ilia State University\"", apartment.NearbyPlaceNames);
        Assert.Equal(2, apartment.BusStopDistanceMinutes);
        Assert.Equal(10, apartment.EntertainmentDistanceMinutes); // mean of the walks found: (6 + 14) / 2
        Assert.Equal("{\"university:gtu\":40,\"university:iliauni\":4}", apartment.DestinationWalkingMinutes);
    }

    [Fact]
    public void ARefusedRequestKeepsTheValueTheListingHad()
    {
        var apartment = Listing();
        apartment.MetroDistanceMinutes = 9;
        apartment.ParkDistanceMinutes = 4;
        apartment.NearbyPlaceNames = "{\"metroDistanceMinutes\":\"Delisi\"}";
        ApartmentWalkingRouteService.ApplyToListing(apartment,
        [
            new() { DestinationKey = "metroDistanceMinutes", Category = "metro", Status = WalkingRouteStatus.Failed }, // Google said 429
            new() { DestinationKey = "parkDistanceMinutes", Category = "park", Status = WalkingRouteStatus.NotFound }, // really none
        ]);
        Assert.Equal(9, apartment.MetroDistanceMinutes);
        Assert.Contains("Delisi", apartment.NearbyPlaceNames);
        Assert.Null(apartment.ParkDistanceMinutes);
    }

    [Fact]
    public async Task PinlessListingsGetTheirGeocodedPointSavedOnce()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AppDbContext(options);
        db.Apartments.AddRange(
            new Apartment { Id = 1, Title = "Measured", Address = "Chitadze 9", District = "Mtatsminda", City = "Tbilisi", WalkingRoutesStatus = WalkingRouteStatus.Completed, MetroDistanceMinutes = 6 },
            new Apartment { Id = 2, Title = "Never measured", Address = "Pekini 10", District = "Vake", City = "Tbilisi" },
            new Apartment { Id = 3, Title = "Has pin", Address = "Vazha 1", City = "Tbilisi", PropertyLatitude = 41.70, PropertyLongitude = 44.75 },
            new Apartment { Id = 4, Title = "Outside Tbilisi answer", Address = "Nowhere 1", City = "Tbilisi" },
            new Apartment { Id = 5, Title = "Hidden import", Address = "Imported 1", City = "Tbilisi", Description = "Nice flat. Source: https://www.myhome.ge/pr/1" },
            new Apartment { Id = 6, Title = "Pending", Address = "Pending 1", City = "Tbilisi", IsApproved = false });
        await db.SaveChangesAsync();

        var calls = new List<string>();
        var http = new HttpClient(new StubHandler((request, _) =>
        {
            var url = request.RequestUri!.ToString();
            calls.Add(url);
            var (lat, lng) = url.Contains("Nowhere") ? (42.29, 43.29) : (41.69, 44.79); // Chiatura vs Tbilisi
            var body = $"{{\"status\":\"OK\",\"results\":[{{\"geometry\":{{\"location\":{{\"lat\":{lat.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"lng\":{lng.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}}}}}]}}";
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
        }));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["GoogleMaps:ApiKey"] = "test" }).Build();
        var service = new ApartmentWalkingRouteService(db, http, config, NullLogger<ApartmentWalkingRouteService>.Instance);

        var toMeasure = await service.SaveMissingPinsAsync(CancellationToken.None);

        Assert.Equal(3, calls.Count); // the listing with a pin is not looked up
        Assert.Equal([2], toMeasure); // the measured one keeps its minutes
        var measured = await db.Apartments.FindAsync(1);
        Assert.Equal(41.69, measured!.PropertyLatitude);
        Assert.Equal(6, measured.MetroDistanceMinutes);
        Assert.Equal("41.690000,44.790000", measured.WalkingRoutesOriginKey);
        Assert.Null((await db.Apartments.FindAsync(4))!.PropertyLatitude); // a Chiatura answer is not saved

        calls.Clear();
        Assert.Empty(await service.SaveMissingPinsAsync(CancellationToken.None));
        Assert.Single(calls); // next start: only the address Google could not place is tried again
    }

    /// <summary>Fake Google: Places finds one place per search, Routes walks 5 minutes to each destination.</summary>
    private sealed class FakeGoogle
    {
        public List<string> PlacesTypes { get; } = [];
        public List<int> MatrixSizes { get; } = [];
        public HashSet<string> FailingTypes { get; } = [];
        public bool FailMatrix { get; set; }

        public HttpClient Client() => new(new StubHandler(async (request, _) =>
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync();
            using var json = System.Text.Json.JsonDocument.Parse(body);
            if (request.RequestUri!.Host.StartsWith("places"))
            {
                var type = json.RootElement.GetProperty("includedPrimaryTypes")[0].GetString()!;
                PlacesTypes.Add(type);
                if (FailingTypes.Contains(type)) return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"places\":[{\"displayName\":{\"text\":\"Place " + type + "\"},\"location\":{\"latitude\":41.713,\"longitude\":44.75},\"rating\":4.9,\"userRatingCount\":500}]}"),
                };
            }
            var count = json.RootElement.GetProperty("destinations").GetArrayLength();
            MatrixSizes.Add(count);
            if (FailMatrix) return new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest) { Content = new StringContent("{}") };
            var cells = string.Join(",", Enumerable.Range(0, count).Select(i =>
                "{\"originIndex\":0,\"destinationIndex\":" + i + ",\"condition\":\"ROUTE_EXISTS\",\"distanceMeters\":400,\"duration\":\"300s\"}"));
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("[" + cells + "]") };
        }));
    }

    private static (AppDbContext Db, Func<FakeGoogle, ApartmentWalkingRouteService> Service) WalkSetup()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var db = new AppDbContext(options);
        db.Apartments.Add(new Apartment { Id = 9, Title = "Vake flat", Address = "Chavchavadze 1", City = "Tbilisi", PropertyLatitude = 41.712, PropertyLongitude = 44.749 });
        db.SaveChanges();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["GoogleMaps:ApiKey"] = "test" }).Build();
        return (db, google => new ApartmentWalkingRouteService(db, google.Client(), config, NullLogger<ApartmentWalkingRouteService>.Instance));
    }

    [Fact]
    public async Task ARetryOnlyAsksGoogleForWhatFailed()
    {
        var (db, service) = WalkSetup();
        await using var _ = db;
        var first = new FakeGoogle();
        first.FailingTypes.Add("supermarket");
        await service(first).CalculateAsync(9, CancellationToken.None);
        Assert.Equal(17, first.PlacesTypes.Count); // every category searched once
        Assert.Equal(WalkingRouteStatus.Partial, (await db.Apartments.FindAsync(9))!.WalkingRoutesStatus);
        Assert.Equal(5, (await db.Apartments.FindAsync(9))!.MetroDistanceMinutes);

        var retry = new FakeGoogle();
        await service(retry).CalculateAsync(9, CancellationToken.None);
        Assert.Equal(["supermarket"], retry.PlacesTypes); // only the failed search
        Assert.Equal([1], retry.MatrixSizes); // only the one new walk
        var apartment = (await db.Apartments.FindAsync(9))!;
        Assert.Equal(WalkingRouteStatus.Completed, apartment.WalkingRoutesStatus);
        Assert.Equal(5, apartment.GroceryDistanceMinutes);
        Assert.Equal(5, apartment.MetroDistanceMinutes); // kept from the first run

        // Complete: another run asks Google nothing at all.
        var again = new FakeGoogle();
        await service(again).CalculateAsync(9, CancellationToken.None);
        Assert.Empty(again.PlacesTypes);
        Assert.Empty(again.MatrixSizes);
    }

    [Fact]
    public async Task AFailedMatrixKeepsThePlacesSoTheRetryOnlyWalks()
    {
        var (db, service) = WalkSetup();
        await using var _ = db;
        var first = new FakeGoogle { FailMatrix = true };
        await service(first).CalculateAsync(9, CancellationToken.None);
        Assert.Equal(17, first.PlacesTypes.Count);
        Assert.Equal(WalkingRouteStatus.Failed, (await db.Apartments.FindAsync(9))!.WalkingRoutesStatus);

        var retry = new FakeGoogle();
        await service(retry).CalculateAsync(9, CancellationToken.None);
        Assert.Empty(retry.PlacesTypes); // the places found the first time are reused
        Assert.Single(retry.MatrixSizes);
        Assert.Equal(WalkingRouteStatus.Completed, (await db.Apartments.FindAsync(9))!.WalkingRoutesStatus);
    }

    [Fact]
    public async Task TheDailyQuotaStopsAllRequestsUntilItResets()
    {
        var (db, service) = WalkSetup();
        await using var _ = db;
        // First search answers "daily quota exceeded"; nothing else may be sent afterwards.
        var calls = 0;
        var http = new HttpClient(new StubHandler((request, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)429)
            {
                Content = new StringContent("{\"error\":{\"status\":\"RESOURCE_EXHAUSTED\",\"message\":\"Quota exceeded for quota metric 'SearchNearby requests' and limit 'SearchNearby requests per day'\"}}"),
            });
        }));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["GoogleMaps:ApiKey"] = "test" }).Build();
        try
        {
            await new ApartmentWalkingRouteService(db, http, config, NullLogger<ApartmentWalkingRouteService>.Instance).CalculateAsync(9, CancellationToken.None);
            Assert.Equal(1, calls); // no retries, no other categories, no matrix
            Assert.True(ApartmentWalkingRouteService.QuotaPausedUntil > DateTime.UtcNow);
            Assert.NotEqual(WalkingRouteStatus.Completed, (await db.Apartments.FindAsync(9))!.WalkingRoutesStatus);
        }
        finally
        {
            ApartmentWalkingRouteService.QuotaPausedUntil = DateTime.MinValue;
        }
    }

    [Fact]
    public void AListingWaitingInTheQueueIsNotQueuedTwice()
    {
        var queue = new WalkingRouteQueue();
        queue.Enqueue(5);
        queue.Enqueue(5);
        queue.Enqueue(6);
        Assert.True(queue.Reader.TryRead(out var first));
        queue.Taken(first);
        Assert.True(queue.Reader.TryRead(out var second));
        Assert.False(queue.Reader.TryRead(out _)); // the second 5 was never added
        Assert.Equal([5, 6], new[] { first, second });
        queue.Enqueue(5); // measured already: may be queued again
        Assert.True(queue.Reader.TryRead(out _));
    }

    [Fact]
    public async Task OnlyUniversitiesWithinFourKilometresAreWalked()
    {
        var (db, service) = WalkSetup();
        await using var _ = db;
        var google = new FakeGoogle();
        await service(google).CalculateAsync(9, CancellationToken.None);
        var near = UniversityDestinations.All.Count(u =>
        {
            static double Rad(double d) => d * Math.PI / 180;
            var h = Math.Pow(Math.Sin(Rad(u.Latitude - 41.712) / 2), 2) + Math.Cos(Rad(41.712)) * Math.Cos(Rad(u.Latitude)) * Math.Pow(Math.Sin(Rad(u.Longitude - 44.749) / 2), 2);
            return 2 * 6371 * Math.Asin(Math.Sqrt(h)) <= ApartmentWalkingRouteService.MaxUniversityKm;
        });
        Assert.InRange(near, 1, 29);
        Assert.Equal(17 + near, google.MatrixSizes[0]); // 17 nearby places + the close universities only
    }

    [Fact]
    public void EveryUniversityOnTheWebsiteListHasACampusPoint()
    {
        Assert.Equal(30, UniversityDestinations.All.Length);
        Assert.Equal(UniversityDestinations.All.Length, UniversityDestinations.All.Select(u => u.Id).Distinct().Count());
        Assert.All(UniversityDestinations.All, u => Assert.InRange(u.Latitude, 41.6, 41.86));
    }
}
