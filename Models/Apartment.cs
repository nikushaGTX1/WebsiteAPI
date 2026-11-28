namespace Website_API.Models;

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

public class Apartment
{
    public int Id { get; set; }
    public string? MyHomeId { get; set; }
    public string? MyHomeStatus { get; set; }
    public DateTime? MyHomeCheckedAt { get; set; }

    // Basic informacia
    public string Title { get; set; } = string.Empty;

    // Optional translations of Title. Null means none: the site shows the original Title.
    [MaxLength(300)] public string? TitleEn { get; set; }
    [MaxLength(300)] public string? TitleKa { get; set; }
    [MaxLength(300)] public string? TitleRu { get; set; }

    public string Description { get; set; } = string.Empty;

    public decimal Price { get; set; }

    public string? Address { get; set; }

    public string? PhoneNumber { get; set; }

    // Private owner contact (only returned to the owner, agents, managers and admins)
    // and the public agent contact shown on the listing.
    public string? OwnerName { get; set; }

    public string? OwnerPhoneNumber { get; set; }

    public string? AgentName { get; set; }

    public string? AgentPhoneNumber { get; set; }

    // Listing options chosen in the upload form.
    public string? ParkingCondition { get; set; }

    public int? ParkingPoints { get; set; }

    public string? ViewType { get; set; }

    public string? MinimumRentalPeriod { get; set; }

    // Earliest date the property can be moved into. Null means available now.
    public DateTime? AvailableFrom { get; set; }

    // Maximum number of occupants the owner/landlord allows. Null means unspecified.
    public int? MaxOccupants { get; set; }

    public string? ImageUrl { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    // Original account that submitted this property. Admins may publish on
    // the uploader's behalf after approval.
    public string? UploadedByUserId { get; set; }

    /// <summary>
    /// The signed-in owner who offered this home through "Submit apartment". The listing is
    /// uploaded under the reviewing agent, so this links it back to the owner's "My listings".
    /// </summary>
    public string? OwnerUserId { get; set; }

    [JsonIgnore]
    public AppUser? UploadedByUser { get; set; }

    // Agent uploads wait for a manager/admin to confirm; admin and manager uploads publish at once.
    public bool IsApproved { get; set; } = true;

    // When staff last confirmed this listing (approval, or a direct staff upload).
    public DateTime? LastConfirmedAt { get; set; }

    // When the listing first became public (direct staff upload, or approval). Saved Velven
    // Match searches count listings published after they were saved as "new" matches.
    public DateTime? PublishedAt { get; set; }


    // Location
    public string City { get; set; } = "Tbilisi";

    public string Region { get; set; } = string.Empty;

    public string District { get; set; } = string.Empty;

    public string Street { get; set; } = string.Empty;

    // Canonical Velven street identity. Text fields remain temporarily for
    // backwards compatibility while existing listings are backfilled.
    public long? StreetId { get; set; }

    public string? BuildingNumber { get; set; }

    [JsonIgnore]
    public CanonicalStreet? CanonicalStreet { get; set; }

    public double? Latitude { get; set; }

    public double? Longitude { get; set; }

    // Independently verified listing point. These values must come from the
    // owner/admin point-selection workflow, never from a street centroid.
    public double? PropertyLatitude { get; set; }

    public double? PropertyLongitude { get; set; }


    // apartamentis detalebi

    public List<ApartmentImage> Images { get; set; } = [];
    public int Rooms { get; set; }

    public int Bedrooms { get; set; }

    public int Bathrooms { get; set; }

    public double SizeSquareMeters { get; set; }

    public int Floor { get; set; }

    public int TotalFloors { get; set; }


    // Features
    public bool HasElevator { get; set; }

    public bool HasParking { get; set; }

    public bool HasBalcony { get; set; }

    public bool HasBathtub { get; set; }

    public bool HasAirConditioning { get; set; }

    public bool HasDishwasher { get; set; }

    public bool IsPetFriendly { get; set; }

    public bool HasHomeOfficeSpace { get; set; }

    public bool HasLargeKitchen { get; set; }

    public bool HasView { get; set; }

    public bool IsFurnished { get; set; }


    // Lifestyle information
    public string ApartmentStyle { get; set; } = string.Empty;

    public string NoiseLevel { get; set; } = string.Empty;

    public string Sunlight { get; set; } = string.Empty;


    // Nearby places in walking minutes
    public int? MetroDistanceMinutes { get; set; }

    public int? GymDistanceMinutes { get; set; }

    public int? ParkDistanceMinutes { get; set; }

    public int? SchoolDistanceMinutes { get; set; }

    public int? KindergartenDistanceMinutes { get; set; }

    public int? UniversityDistanceMinutes { get; set; }

    public int? GroceryDistanceMinutes { get; set; }

    public int? PharmacyDistanceMinutes { get; set; }

    public int? CafeDistanceMinutes { get; set; }

    // Walking minutes to the nearest electric-vehicle charging station.
    public int? EvChargerDistanceMinutes { get; set; }

    // Walking minutes to the nearest pet shop and veterinary clinic.
    public int? PetStoreDistanceMinutes { get; set; }
    public int? VeterinaryDistanceMinutes { get; set; }

    // Walking minutes to the nearest bus stop (Velven Match "Public transport").
    public int? BusStopDistanceMinutes { get; set; }

    // Walking minutes to the nearest playground (Velven Match "Children's or sports playground").
    public int? PlaygroundDistanceMinutes { get; set; }

    // Walking minutes to the nearest restaurant (averaged with the café for "Cafés, restaurants
    // and meeting places").
    public int? RestaurantDistanceMinutes { get; set; }

    // Mean walking minutes to the nearest bar, night club and cinema that were found
    // (Velven Match "Places to go out"). Measured at upload with the other walks.
    public int? EntertainmentDistanceMinutes { get; set; }

    // Names of the nearest places as JSON, keyed like the minutes fields
    // ({"groceryDistanceMinutes":"Carrefour", ...}). Measured once, at upload.
    [MaxLength(4000)]
    public string? NearbyPlaceNames { get; set; }

    // Walking routes (ApartmentWalkingRoute rows) are calculated in the background after the
    // listing is created or its location changes. Velven Match never calls Google itself.

    /// <summary>NotCalculated, Pending, Completed, Partial, Failed or NoLocation.</summary>
    [MaxLength(20)]
    public string WalkingRoutesStatus { get; set; } = Models.WalkingRouteStatus.NotCalculated;

    public DateTime? WalkingRoutesCalculatedAt { get; set; }

    /// <summary>The location the routes were measured from; a different one means recalculate.</summary>
    [MaxLength(300)]
    public string? WalkingRoutesOriginKey { get; set; }

    [MaxLength(500)]
    public string? WalkingRoutesError { get; set; }

    /// <summary>
    /// Saved walking minutes to fixed destinations, for Velven Match:
    /// {"university:iliauni":31,"university:gtu":12,...}. Copied from ApartmentWalkingRoute rows.
    /// </summary>
    [MaxLength(4000)]
    public string? DestinationWalkingMinutes { get; set; }

    [JsonIgnore]
    public List<FavoriteApartment> FavoritedBy { get; set; } = [];

    [JsonIgnore]
    public List<ListingUpload> ListingUploads { get; set; } = [];
}
