using LegoList.Data;
using LegoList.Models;
using LegoList.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LegoList.Controllers;

[ApiController]
[Authorize]
[Route("api/lists/{listId}/sets")]
public class SetsController(
    LegoListDbContext db,
    UserService userService,
    RebrickableService rebrickableService,
    ILogger<SetsController> logger) : ControllerBase
{
    private async Task<SetList?> GetOwnedListAsync(int listId)
    {
        var user = await userService.GetOrCreateAsync(User);
        if (user is null) return null;
        return await db.SetLists.FirstOrDefaultAsync(l => l.Id == listId && l.UserId == user.Id);
    }

    // A cached row with no name usually means an earlier lookup came back empty; look again after this long.
    private static readonly TimeSpan EmptyMetadataRetryAfter = TimeSpan.FromHours(1);

    /// <summary>
    /// Returns cached metadata, or fetches it from Rebrickable. Only definitive answers are stored:
    /// a rate limit or outage must not leave a permanently empty row behind.
    /// </summary>
    private async Task<(SetMetadata? Metadata, bool LookupFailed)> ResolveMetadataAsync(string setNumber, bool force = false)
    {
        var cached = await db.SetMetadatas.FindAsync(setNumber);
        if (!force && cached is not null && (cached.Name is not null || cached.FetchedAt > DateTime.UtcNow - EmptyMetadataRetryAfter))
            return (cached, false);

        var fetched = await rebrickableService.FetchAsync(setNumber);

        if (!fetched.Cacheable)
        {
            // The set number comes from the user; strip line breaks so it can't forge log lines.
            var logSafe = setNumber.Replace("\r", "").Replace("\n", "");
            logger.LogWarning("Rebrickable lookup for {SetNumber} failed; not caching so it is retried next time", logSafe);
            var transient = cached ?? new SetMetadata
            {
                SetNumber = setNumber,
                Name = fetched.Name,
                Theme = fetched.Theme,
                ImageUrl = fetched.ImageUrl,
                PieceCount = fetched.PieceCount,
                FetchedAt = DateTime.UtcNow
            };
            return (transient, true);
        }

        if (cached is not null)
        {
            cached.Name = fetched.Name;
            cached.Theme = fetched.Theme;
            cached.ImageUrl = fetched.ImageUrl;
            cached.PieceCount = fetched.PieceCount;
            cached.FetchedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            return (cached, false);
        }

        try
        {
            var metadata = new SetMetadata
            {
                SetNumber = setNumber,
                Name = fetched.Name,
                Theme = fetched.Theme,
                ImageUrl = fetched.ImageUrl,
                PieceCount = fetched.PieceCount,
                FetchedAt = DateTime.UtcNow
            };
            db.SetMetadatas.Add(metadata);
            await db.SaveChangesAsync();
            return (metadata, false);
        }
        catch (DbUpdateException)
        {
            // Another concurrent request cached it first; reload
            db.ChangeTracker.Clear();
            return (await db.SetMetadatas.FindAsync(setNumber), false);
        }
    }

    [HttpGet]
    public async Task<IActionResult> GetAll(int listId)
    {
        var list = await GetOwnedListAsync(listId);
        if (list is null) return NotFound();

        var sets = await db.LegoSets
            .Where(s => s.SetListId == listId)
            .Select(s => new
            {
                s.Id,
                s.SetNumber,
                s.Theme,
                s.Name,
                s.Quantity,
                s.SetListId,
                s.Built,
                s.DisplayLocation,
                s.PurchasePrice,
                s.Notes,
                s.AddedAt,
                ImageUrl = s.SetMetadata != null ? s.SetMetadata.ImageUrl : null,
                PieceCount = s.SetMetadata != null ? s.SetMetadata.PieceCount : (int?)null
            })
            .ToListAsync();
        return Ok(sets);
    }

    /// <summary>
    /// Looks a set number up on Rebrickable without adding anything, so the user can confirm it's the
    /// set they meant. The result is cached, so adding the set right after doesn't call Rebrickable again.
    /// </summary>
    [HttpGet("preview")]
    public async Task<IActionResult> Preview(int listId, [FromQuery] string setNumber)
    {
        var list = await GetOwnedListAsync(listId);
        if (list is null) return NotFound();
        if (string.IsNullOrWhiteSpace(setNumber)) return BadRequest(new { Error = "A set number is required." });

        var (metadata, lookupFailed) = await ResolveMetadataAsync(setNumber);
        return Ok(new
        {
            SetNumber = setNumber,
            metadata?.Name,
            metadata?.Theme,
            metadata?.ImageUrl,
            metadata?.PieceCount,
            Found = metadata?.Name is not null,
            LookupFailed = lookupFailed
        });
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> Get(int listId, int id)
    {
        var list = await GetOwnedListAsync(listId);
        if (list is null) return NotFound();

        var set = await db.LegoSets
            .Where(s => s.Id == id && s.SetListId == listId)
            .Select(s => new
            {
                s.Id,
                s.SetNumber,
                s.Theme,
                s.Name,
                s.Quantity,
                s.SetListId,
                s.Built,
                s.DisplayLocation,
                s.PurchasePrice,
                s.Notes,
                s.AddedAt,
                ImageUrl = s.SetMetadata != null ? s.SetMetadata.ImageUrl : null,
                PieceCount = s.SetMetadata != null ? s.SetMetadata.PieceCount : (int?)null
            })
            .FirstOrDefaultAsync();
        return set is null ? NotFound() : Ok(set);
    }

    [HttpPost]
    public async Task<IActionResult> Create(int listId, [FromBody] CreateSetRequest request)
    {
        var list = await GetOwnedListAsync(listId);
        if (list is null) return NotFound();

        var (metadata, lookupFailed) = await ResolveMetadataAsync(request.SetNumber);

        var set = new LegoSet
        {
            SetListId = listId,
            SetNumber = request.SetNumber,
            Name = metadata?.Name ?? string.Empty,
            Theme = metadata?.Theme ?? string.Empty,
            Quantity = request.Quantity,
            AddedAt = DateTime.UtcNow
        };
        db.LegoSets.Add(set);
        await db.SaveChangesAsync();
        logger.LogInformation("Added set {SetId} ({SetNumber}) to list {ListId}", set.Id, set.SetNumber, listId);

        // Return the same shape as GetAll, not the entity: set.SetList.User... forms a
        // cycle that would make serialization throw (HTTP 500).
        return CreatedAtAction(nameof(GetAll), new { listId }, new
        {
            set.Id,
            set.SetNumber,
            set.Theme,
            set.Name,
            set.Quantity,
            set.SetListId,
            set.Built,
            set.DisplayLocation,
            set.PurchasePrice,
            set.Notes,
            set.AddedAt,
            ImageUrl = metadata?.ImageUrl,
            PieceCount = metadata?.PieceCount,
            // True when Rebrickable couldn't be reached (rate limit/outage): the set was added
            // without details, and the refresh action can fill them in later.
            LookupFailed = lookupFailed
        });
    }

    /// <summary>
    /// Moves a set to another of the user's lists. If the target already has that set number,
    /// the quantities are added together instead of listing the set twice.
    /// </summary>
    [HttpPost("{id}/move")]
    public async Task<IActionResult> Move(int listId, int id, [FromBody] MoveSetRequest request)
    {
        var list = await GetOwnedListAsync(listId);
        if (list is null) return NotFound();

        if (request.TargetListId == listId)
            return BadRequest(new { Error = "The set is already in that list." });

        var target = await GetOwnedListAsync(request.TargetListId);
        if (target is null) return NotFound();

        var set = await db.LegoSets.FirstOrDefaultAsync(s => s.Id == id && s.SetListId == listId);
        if (set is null) return NotFound();

        var existing = await db.LegoSets.FirstOrDefaultAsync(s => s.SetListId == target.Id && s.SetNumber == set.SetNumber);
        var movedId = set.Id;
        if (existing is not null)
        {
            existing.Absorb(set);
            db.LegoSets.Remove(set);
        }
        else
        {
            set.SetListId = target.Id;
        }
        await db.SaveChangesAsync();

        logger.LogInformation("Moved set {SetId} from list {FromId} to list {ToId}", movedId, listId, target.Id);
        return Ok(new
        {
            Id = existing?.Id ?? movedId,
            SetListId = target.Id,
            TargetListName = target.Name,
            CombinedWithExisting = existing is not null
        });
    }

    /// <summary>Looks the set up on Rebrickable again (ignoring the cache) and fills in its details.</summary>
    [HttpPost("{id}/refresh")]
    public async Task<IActionResult> Refresh(int listId, int id)
    {
        var list = await GetOwnedListAsync(listId);
        if (list is null) return NotFound();

        var setNumber = await db.LegoSets
            .Where(s => s.Id == id && s.SetListId == listId)
            .Select(s => s.SetNumber)
            .FirstOrDefaultAsync();
        if (setNumber is null) return NotFound();

        var (metadata, lookupFailed) = await ResolveMetadataAsync(setNumber, force: true);
        if (lookupFailed)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                Error = "Couldn't reach Rebrickable right now (it may be rate limiting). Try again in a minute."
            });
        }

        // ResolveMetadataAsync may reset the change tracker, so load the set afterwards.
        var set = await db.LegoSets.FirstAsync(s => s.Id == id && s.SetListId == listId);
        var found = metadata?.Name is not null;
        if (found)
        {
            // Only fill in what Rebrickable returned; don't blank out anything the user typed.
            set.Name = metadata!.Name!;
            if (metadata.Theme is not null) set.Theme = metadata.Theme;
            await db.SaveChangesAsync();
        }

        return Ok(new
        {
            set.Id,
            set.SetNumber,
            set.Theme,
            set.Name,
            set.Quantity,
            set.SetListId,
            set.Built,
            set.DisplayLocation,
            set.PurchasePrice,
            set.Notes,
            set.AddedAt,
            ImageUrl = metadata?.ImageUrl,
            PieceCount = metadata?.PieceCount,
            Found = found
        });
    }

    [HttpPut("{id}")]
    public async Task<IActionResult> Update(int listId, int id, [FromBody] SetRequest request)
    {
        var list = await GetOwnedListAsync(listId);
        if (list is null) return NotFound();

        var set = await db.LegoSets.FirstOrDefaultAsync(s => s.Id == id && s.SetListId == listId);
        if (set is null) return NotFound();

        set.SetNumber = request.SetNumber;
        set.Theme = request.Theme;
        set.Name = request.Name;
        set.Quantity = request.Quantity;
        await db.SaveChangesAsync();
        return NoContent();
    }

    /// <summary>Saves the user's own details about a set. Leaves the Rebrickable-sourced fields alone.</summary>
    [HttpPut("{id}/details")]
    public async Task<IActionResult> UpdateDetails(int listId, int id, [FromBody] SetDetailsRequest request)
    {
        var list = await GetOwnedListAsync(listId);
        if (list is null) return NotFound();

        var set = await db.LegoSets.FirstOrDefaultAsync(s => s.Id == id && s.SetListId == listId);
        if (set is null) return NotFound();

        if (request.Quantity < 1)
            return BadRequest(new { Error = "Quantity must be at least 1." });
        if (request.PurchasePrice is < 0 or > MaxPurchasePrice)
            return BadRequest(new { Error = "Purchase price must be between 0 and 99,999,999.99." });
        if (request.DisplayLocation?.Length > MaxLocationLength)
            return BadRequest(new { Error = $"Display location can be at most {MaxLocationLength} characters." });
        if (request.Notes?.Length > MaxNotesLength)
            return BadRequest(new { Error = $"Notes can be at most {MaxNotesLength} characters." });

        set.Quantity = request.Quantity;
        set.Built = request.Built;
        set.DisplayLocation = string.IsNullOrWhiteSpace(request.DisplayLocation) ? null : request.DisplayLocation.Trim();
        set.PurchasePrice = request.PurchasePrice is { } price ? Math.Round(price, 2) : null;
        set.Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes;
        await db.SaveChangesAsync();
        return NoContent();
    }

    private const decimal MaxPurchasePrice = 99_999_999.99m; // NUMERIC(10,2)
    private const int MaxLocationLength = 255;
    private const int MaxNotesLength = 4000;

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int listId, int id)
    {
        var list = await GetOwnedListAsync(listId);
        if (list is null) return NotFound();

        var set = await db.LegoSets.FirstOrDefaultAsync(s => s.Id == id && s.SetListId == listId);
        if (set is null) return NotFound();

        db.LegoSets.Remove(set);
        await db.SaveChangesAsync();
        logger.LogInformation("Deleted set {SetId} from list {ListId}", id, listId);
        return NoContent();
    }
}

public record CreateSetRequest(string SetNumber, int Quantity);

public record MoveSetRequest(int TargetListId);
public record SetRequest(string SetNumber, string Theme, string Name, int Quantity);
public record SetDetailsRequest(int Quantity, bool Built, string? DisplayLocation, decimal? PurchasePrice, string? Notes);
