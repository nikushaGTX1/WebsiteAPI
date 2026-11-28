using System.Text.RegularExpressions;
using Website_API.Models;

namespace Website_API.Services;

/// <summary>
/// Velven Match budget excess (same table as the website's budgetExcessLimitUsd): a home may
/// cost up to this much above the client's maximum and still appear, ranked after homes inside
/// the budget; anything dearer is not shown.
///   maximum $2,000 or more: +$300 · $1,000-$1,999: +$200 · below $1,000: +$150
/// </summary>
public static class RentalBudgetPolicy
{
    public static decimal Tolerance(decimal max) =>
        max >= 2000m ? 300m : max >= 1000m ? 200m : 150m;

    /// <summary>The highest price shown for this maximum (a zero maximum means "no limit").</summary>
    public static decimal MaxRecommendedPrice(decimal budgetMax, string? propertyGoal)
    {
        var max = Math.Round(budgetMax, 2);
        var rent = string.Equals(propertyGoal, "Rent", StringComparison.OrdinalIgnoreCase);
        // Rentals only: +$150/+$200/+$300 would mean nothing on a $100,000 purchase.
        return !rent || max <= 0 ? max : max + Tolerance(max);
    }

    /// <summary>A zero maximum means "no limit".</summary>
    public static bool IsWithinCeiling(decimal price, decimal budgetMax, string? propertyGoal) =>
        budgetMax <= 0 || price <= 0 || price <= MaxRecommendedPrice(budgetMax, propertyGoal);
}

/// <summary>
/// The priority codes a Velven Match profile may rank. Clinics, the city centre, a
/// client-selected point and company lease were removed; metro is its own option (not
/// "public transport", which is the bus stop); the café and
/// playground variants were merged into CafesNearby and PlaygroundNearby.
/// </summary>
/// <summary>
/// Strict bedroom filter (same as the website's bedroomsAllowed): never fewer than the smallest
/// requested count, and at most 3 more than the largest (2 requested: 2-5 bedrooms shown).
/// </summary>
public static class BedroomRule
{
    public static bool Allows(int bedrooms, IReadOnlyCollection<int> wanted)
    {
        // A studio (exactly 0) counts as 1 bedroom, both in the request and in the listing.
        var counts = wanted.Where(count => count >= 0).Select(count => count == 0 ? 1 : count).ToList();
        if (counts.Count == 0) return true;
        // A negative count is broken data: not verifiable, so it is not passed off as a studio.
        if (bedrooms < 0) return false;
        var listing = bedrooms == 0 ? 1 : bedrooms;
        return listing >= counts.Min() && listing <= counts.Max() + 3;
    }
}

public static class VelvenMatchPriorities
{
    public static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "MetroNearby", "OfficeNearby", "SchoolNearby", "KindergartenNearby", "GymNearby", "ParkNearby", "UniversityNearby",
        "SupermarketNearby", "PharmacyNearby", "EverydayServicesNearby", "PlaygroundNearby", "PublicTransportNearby",
        "CafesNearby", "EntertainmentNearby", "Workspace", "Parking", "QuietStreet", "AwayFromNightlife",
        "BalconyOrTerrace", "MultipleBathrooms", "SecurityOrConcierge", "ModernMaintainedBuilding", "IsolatedBedrooms",
        "ModernStyle", "VintageStyle",
    };

    /// <summary>True when every ranked priority is one the questionnaire still offers.</summary>
    public static bool AreAllowed(IEnumerable<string>? priorities) =>
        priorities is null || priorities.All(Allowed.Contains);

    /// <summary>Reads "topPriorities" from a raw profile; absent means none.</summary>
    public static bool AreAllowed(System.Text.Json.JsonElement profile) =>
        !profile.TryGetProperty("topPriorities", out var list) ||
        list.ValueKind != System.Text.Json.JsonValueKind.Array ||
        list.EnumerateArray().All(item => item.ValueKind == System.Text.Json.JsonValueKind.String && Allowed.Contains(item.GetString()!));
}

/// <summary>
/// Whether a listing explicitly refuses the user's pets. An unticked "Pet friendly" box is not a
/// refusal; only the listing's own text ("No pets", "No dogs", "small dogs only"...) counts.
/// Mirrors petPermission() on the website.
/// </summary>
public static class PetPolicy
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex NoPets = new(
        @"pet[\s-]*friendly:\s*no\b|pets?(?:\s+allowed)?:\s*(?:no|not allowed)\b|\bno pets\b|pets? (?:are )?not (?:allowed|permitted)|without pets|შინაური ცხოველ\S*\s+(?:არ|აკრძალ)|ცხოველები\s+(?:არ|აკრძალ)|ცხოველების გარეშე|без (?:домашних )?животных|животны\S* (?:не допуска|запрещ)",
        Options);
    private static readonly Regex NoDogs = new(
        @"\bno dogs\b|dogs? (?:are )?not (?:allowed|permitted)|ძაღლ\S*\s+(?:არ|აკრძალ)|без собак|собаки? запрещ",
        Options);
    private static readonly Regex NoCats = new(
        @"\bno cats\b|cats? (?:are )?not (?:allowed|permitted)|კატ\S*\s+(?:არ|აკრძალ)|без кош",
        Options);
    private static readonly Regex SmallDogsOnly = new(
        @"small (?:dogs?|pets?) only|only small (?:dogs?|pets?)|მხოლოდ პატარა|только (?:маленьк|мелк)",
        Options);
    private static readonly Regex NoLargeDogs = new(
        @"no (?:large|big) dogs|large dogs? (?:are )?not (?:allowed|permitted)|без крупных собак",
        Options);

    public static bool IsProhibited(Apartment apartment, IReadOnlyCollection<string> pets, string? dogSize)
    {
        if (pets.Count == 0) return false;
        var text = $"{apartment.Title} {apartment.Description}";
        if (NoPets.IsMatch(text)) return true;
        var dog = pets.Contains("Dog", StringComparer.OrdinalIgnoreCase);
        if (dog && NoDogs.IsMatch(text)) return true;
        if (dog && !string.IsNullOrEmpty(dogSize) &&
            !dogSize.Equals("Small", StringComparison.OrdinalIgnoreCase) && SmallDogsOnly.IsMatch(text))
            return true;
        if (dog && string.Equals(dogSize, "Large", StringComparison.OrdinalIgnoreCase) && NoLargeDogs.IsMatch(text))
            return true;
        return pets.Contains("Cat", StringComparer.OrdinalIgnoreCase) && NoCats.IsMatch(text);
    }
}
