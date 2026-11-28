namespace Website_API.DTO;

public class HomeMatchProfileRequest
{
    public string PropertyGoal { get; set; } = string.Empty;

    /// <summary>"Apartment" or "House"; empty on older clients (= Apartment).</summary>
    public string? HomeType { get; set; }

    /// <summary>Every accepted type; empty on older clients.</summary>
    public List<string> HomeTypes { get; set; } = [];

    public List<string> Districts { get; set; } = [];
    public bool LocationFlexible { get; set; }

    public string? ProximityTarget { get; set; }
    public string? ProximityAddress { get; set; }
    public double? ProximityLatitude { get; set; }
    public double? ProximityLongitude { get; set; }

    /// <summary>Follow-up to "Business professional": "NearOffice" or "HomeBusiness".</summary>
    public string? BusinessMode { get; set; }
    public string? OfficeAddress { get; set; }
    public double? OfficeLatitude { get; set; }
    public double? OfficeLongitude { get; set; }

    /// <summary>Follow-up to "Student": NearUniversity, NearMetro or NoPreference.</summary>
    public string? StudentUniversityMode { get; set; }

    /// <summary>Chosen university id (website list, e.g. "iliauni").</summary>
    public string? StudentUniversityId { get; set; }

    public decimal BudgetMin { get; set; }
    public decimal BudgetMax { get; set; }
    public string Currency { get; set; } = "USD";
    public bool? IncludesUtilities { get; set; }

    public string HouseholdType { get; set; } = string.Empty;
    public int Adults { get; set; } = 1;
    public int Children { get; set; }
    public List<string> ChildrenAgeGroups { get; set; } = [];

    public int? Bedrooms { get; set; }

    /// <summary>Several bedroom counts may be chosen; the smallest and largest bound the filter.</summary>
    public List<int> BedroomChoices { get; set; } = [];

    /// <summary>The client's ranked priorities (codes from VelvenMatchPriorities.Allowed).</summary>
    public List<string> TopPriorities { get; set; } = [];
    public string? AdditionalRoom { get; set; }

    public string? RentalDuration { get; set; }
    public string? MoveInTiming { get; set; }
    public DateTime? MoveInDate { get; set; }
    public string? PurchaseTiming { get; set; }

    public List<string> Transportation { get; set; } = [];
    public int? MetroDistanceMinutes { get; set; }
    public bool ParkingAutomaticallyPrioritized { get; set; }
    // "Electric" or "Fuel" when Car is selected.
    public string? CarFuelType { get; set; }

    public List<string> Lifestyles { get; set; } = [];

    // Nullable: the Buy questionnaire never asks about pets and sends null.
    public bool? HasPet { get; set; }
    // Every pet the user lives with ("Dog", "Cat", "Other"); a dog also has a size.
    public List<string> PetTypes { get; set; } = [];
    public string? PetType { get; set; }
    public string? DogSize { get; set; }

    public List<string> MainPreferences { get; set; } = [];
    public List<string> AdditionalRequirements { get; set; } = [];

    public string? AdditionalNotes { get; set; }
}