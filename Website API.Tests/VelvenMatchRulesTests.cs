using Website_API.DTO;
using Website_API.Models;
using Website_API.Services;
using Xunit;

namespace Website_API.Tests;

/// <summary>Velven Match rules shared with the website: priorities, bedrooms, no price/location points.</summary>
public sealed class VelvenMatchRulesTests
{
    [Theory]
    [InlineData("MetroNearby")]
    [InlineData("ClinicNearby")]
    [InlineData("CityCenterNearby")]
    [InlineData("SelectedLocationNearby")]
    [InlineData("CompanyLeaseAvailable")]
    [InlineData("CafesOrCoworkingNearby")]
    [InlineData("PlaygroundOrSportsFieldNearby")]
    public void RemovedOrMergedPrioritiesCannotBeSubmitted(string code) =>
        Assert.False(VelvenMatchPriorities.AreAllowed(["ParkNearby", code]));

    [Fact]
    public void CurrentPrioritiesAreAccepted() =>
        Assert.True(VelvenMatchPriorities.AreAllowed(["PublicTransportNearby", "CafesNearby", "PlaygroundNearby", "OfficeNearby", "UniversityNearby"]));

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public void BedroomsAreStrictUpToThreeMore(int bedrooms, bool allowed) =>
        Assert.Equal(allowed, BedroomRule.Allows(bedrooms, [2]));

    [Fact]
    public void NoBedroomChoiceAllowsAnyHome() => Assert.True(BedroomRule.Allows(9, []));

    [Fact]
    public void ScoreHasNoBudgetLocationOrBedroomPoints()
    {
        var profile = new HomeMatchProfileRequest { PropertyGoal = "Rent", BudgetMax = 1000, Districts = ["Vake"], Bedrooms = 2 };
        Apartment Home(decimal price, string district, int bedrooms) => new() { Title = "Flat", Price = price, District = district, Bedrooms = bedrooms };
        var scorer = new HomeMatchScorer();
        var inside = scorer.Score(Home(800, "Vake", 2), profile);
        var outside = scorer.Score(Home(1150, "Gldani", 4), profile);
        Assert.Equal(inside.MatchScore, outside.MatchScore);
        Assert.DoesNotContain(inside.ScoreBreakdown, item => item.Label is "Budget" or "Location");
    }
}
