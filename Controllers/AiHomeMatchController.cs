using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Website_API.Data;
using Website_API.DTO;
using Website_API.Services;

namespace Website_API.Controllers;

[ApiController]
[Route("api/ai-home-match")]
public class AiHomeMatchController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly HomeMatchScorer _scorer;

    public AiHomeMatchController(
        AppDbContext context,
        HomeMatchScorer scorer)
    {
        _context = context;
        _scorer = scorer;
    }

    [HttpPost("matches")]
    public async Task<ActionResult<HomeMatchResponseDto>> FindMatches(
        [FromBody] HomeMatchProfileRequest request,
        [FromQuery] int maxResults = 50,
        [FromQuery] int page = 1,
        CancellationToken cancellationToken = default)
    {
        maxResults = Math.Clamp(maxResults, 1, 100);

        if (request.BudgetMin < 0)
        {
            return BadRequest(new
            {
                message = "Minimum budget cannot be negative."
            });
        }

        if (request.BudgetMax < request.BudgetMin)
        {
            return BadRequest(new
            {
                message = "Maximum budget cannot be lower than minimum budget."
            });
        }

        if (!VelvenMatchPriorities.AreAllowed(request.TopPriorities))
        {
            return BadRequest(new { message = "One of the chosen priorities is no longer offered." });
        }

        if (request.Adults < 1)
        {
            return BadRequest(new
            {
                message = "At least one adult is required."
            });
        }

        // Only public listings: one still waiting for approval is never a match.
        var apartments = await ApartmentCatalogue.Published(_context.Apartments.AsNoTracking())
            .ToListAsync(cancellationToken);
        // One parking answer for scoring, the cards and "Why it fits you" (see ListingParking).
        foreach (var apartment in apartments) apartment.HasParking = ListingParking.Has(apartment);

        // Hard filters shared with the website: the budget ceiling (with the rental tolerance)
        // and listings that explicitly refuse the user's pets.
        var pets = request.PetTypes.Count > 0
            ? request.PetTypes
            : request.HasPet == true && !string.IsNullOrWhiteSpace(request.PetType) && request.PetType != "None"
                ? [request.PetType]
                : request.HasPet == true ? ["Other"] : [];
        var rent = string.Equals(request.PropertyGoal, "Rent", StringComparison.OrdinalIgnoreCase);
        var allMatches = apartments
            .Where(apartment =>
                RentalBudgetPolicy.IsWithinCeiling(apartment.Price, request.BudgetMax, request.PropertyGoal))
            // Pets: same rule as the website (an unticked "Pet friendly" box or a wrong pet type/size is a no).
            .Where(apartment => !rent || HomeMatchRequirements.PetPermission(apartment, pets, request.DogSize) != "prohibited")
            // Bedrooms are a strict filter: the requested count up to 3 more, never fewer.
            .Where(apartment => BedroomRule.Allows(apartment.Bedrooms,
                request.BedroomChoices.Count > 0 ? request.BedroomChoices : request.Bedrooms is int one ? [one] : []))
            .Select(apartment => _scorer.Score(apartment, request))
            .OrderByDescending(match => match.MatchScore)
            .ToList();

        page = Math.Clamp(page, 1, 100000);
        var matches = allMatches.Skip((page - 1) * maxResults).Take(maxResults).ToList();

        return Ok(new HomeMatchResponseDto
        {
            TotalMatches = allMatches.Count,
            Matches = matches
        });
    }
}
