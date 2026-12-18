using LegoList.Controllers;
using LegoList.Data;
using LegoList.Models;
using LegoList.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace LegoList.Api.Tests.Controllers;

public class SetsControllerTests
{
    // ── Helpers ──────────────────────────────────────────────────────────────

    private static RebrickableService CreateRebrickable(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var http = new HttpClient(new StubHttpMessageHandler(respond))
        {
            BaseAddress = new Uri("https://rebrickable.com/")
        };
        return new RebrickableService(http, NullLogger<RebrickableService>.Instance);
    }

    private static RebrickableService NotFoundRebrickable()
        => CreateRebrickable(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

    private static HttpResponseMessage Json(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>Creates a fresh DB, seeds a user and a list, and wires up a controller.</summary>
    private static (SetsController controller, LegoListDbContext db, User user, SetList list) Scaffold(
        string sub = "sub-1",
        RebrickableService? rebrickable = null)
    {
        var db = TestHelpers.CreateDb();
        var user = new User { GoogleSub = sub, Email = "test@example.com", CreatedAt = DateTime.UtcNow };
        db.Users.Add(user);
        db.SaveChanges();
        var list = new SetList { Name = "Test List", UserId = user.Id };
        db.SetLists.Add(list);
        db.SaveChanges();

        var controller = new SetsController(
                db,
                new UserService(db),
                rebrickable ?? NotFoundRebrickable(),
                NullLogger<SetsController>.Instance)
            .WithUser(TestHelpers.CreatePrincipal(sub));

        return (controller, db, user, list);
    }

    // ── GetAll ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetAll_ReturnsNotFound_WhenListNotOwned()
    {
        var (controller, _, _, _) = Scaffold();

        var result = await controller.GetAll(999);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task GetAll_ReturnsOk_WithSetsInList()
    {
        var (controller, db, _, list) = Scaffold();
        db.LegoSets.Add(new LegoSet { SetNumber = "75192", Name = "Falcon", Theme = "SW", Quantity = 2, SetListId = list.Id });
        await db.SaveChangesAsync();

        var result = await controller.GetAll(list.Id);

        var ok = Assert.IsType<OkObjectResult>(result);
        var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        Assert.Equal(1, doc.RootElement.GetArrayLength());
        Assert.Equal("75192", doc.RootElement[0].GetProperty("SetNumber").GetString());
    }

    [Fact]
    public async Task GetAll_ReturnsEmptyArray_WhenNoSets()
    {
        var (controller, _, _, list) = Scaffold();

        var result = await controller.GetAll(list.Id);

        var ok = Assert.IsType<OkObjectResult>(result);
        var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        Assert.Equal(0, doc.RootElement.GetArrayLength());
    }

    // ── Create ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Create_ReturnsNotFound_WhenListNotOwned()
    {
        var (controller, _, _, _) = Scaffold();

        var result = await controller.Create(999, new CreateSetRequest("75192", 1));

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Create_UsesCachedMetadata_WhenAlreadyStored()
    {
        var (controller, db, _, list) = Scaffold();
        db.SetMetadatas.Add(new SetMetadata
        {
            SetNumber = "75192",
            Name = "Millennium Falcon",
            Theme = "Star Wars",
            FetchedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var result = await controller.Create(list.Id, new CreateSetRequest("75192", 1));

        Assert.IsType<CreatedAtActionResult>(result);
        var legoSet = db.LegoSets.Single();
        Assert.Equal("Millennium Falcon", legoSet.Name);
        Assert.Equal("Star Wars", legoSet.Theme);
    }

    [Fact]
    public async Task Create_RecordsWhenTheSetWasAdded()
    {
        var (controller, db, _, list) = Scaffold();
        db.SetMetadatas.Add(new SetMetadata { SetNumber = "75192", Name = "Millennium Falcon", Theme = "Star Wars", FetchedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var before = DateTime.UtcNow;

        await controller.Create(list.Id, new CreateSetRequest("75192", 1));

        var addedAt = db.LegoSets.Single().AddedAt;
        Assert.NotNull(addedAt);
        Assert.InRange(addedAt!.Value, before, DateTime.UtcNow);
    }

    [Fact]
    public async Task Create_ResponseBody_SerializesWithoutCycle()
    {
        var (controller, db, _, list) = Scaffold();
        db.SetMetadatas.Add(new SetMetadata
        {
            SetNumber = "75192",
            Name = "Millennium Falcon",
            Theme = "Star Wars",
            ImageUrl = "https://example.com/75192.jpg",
            PieceCount = 7541,
            FetchedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        var result = await controller.Create(list.Id, new CreateSetRequest("75192", 1));

        // Regression: returning the entity (set.SetList.User...) threw an object-cycle error.
        var created = Assert.IsType<CreatedAtActionResult>(result);
        var doc = JsonDocument.Parse(JsonSerializer.Serialize(created.Value));
        Assert.Equal("Millennium Falcon", doc.RootElement.GetProperty("Name").GetString());
        Assert.Equal(7541, doc.RootElement.GetProperty("PieceCount").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("SetList", out _));
    }

    [Fact]
    public async Task Create_FetchesAndCachesMetadata_WhenNotCached()
    {
        var rebrickable = CreateRebrickable(_ => Json(
            "{\"name\":\"Falcon\",\"theme_id\":null,\"set_img_url\":\"https://img.com/f.jpg\",\"num_parts\":7541}"));
        var (controller, db, _, list) = Scaffold(rebrickable: rebrickable);

        var result = await controller.Create(list.Id, new CreateSetRequest("75192", 1));

        Assert.IsType<CreatedAtActionResult>(result);
        Assert.Equal(1, db.SetMetadatas.Count());
        var cached = db.SetMetadatas.Single();
        Assert.Equal("75192", cached.SetNumber);
        Assert.Equal("Falcon", cached.Name);
        Assert.Equal("https://img.com/f.jpg", cached.ImageUrl);
        Assert.Equal(7541, cached.PieceCount);
    }

    [Fact]
    public async Task Create_UsesEmptyStrings_WhenMetadataFetchFails()
    {
        var (controller, db, _, list) = Scaffold(); // rebrickable returns 404

        var result = await controller.Create(list.Id, new CreateSetRequest("99999", 1));

        Assert.IsType<CreatedAtActionResult>(result);
        var legoSet = db.LegoSets.Single();
        Assert.Equal(string.Empty, legoSet.Name);
        Assert.Equal(string.Empty, legoSet.Theme);
    }

    [Fact]
    public async Task Create_DoesNotCacheMetadata_WhenRebrickableIsRateLimited()
    {
        var rebrickable = CreateRebrickable(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var (controller, db, _, list) = Scaffold(rebrickable: rebrickable);

        var result = await controller.Create(list.Id, new CreateSetRequest("75192", 1));

        Assert.IsType<CreatedAtActionResult>(result);
        Assert.Equal(1, db.LegoSets.Count());   // the set is still added
        Assert.Empty(db.SetMetadatas);          // but the failure isn't remembered
    }

    [Fact]
    public async Task Create_RetriesLookup_AfterEarlierFailureWasNotCached()
    {
        var fail = true;
        var rebrickable = CreateRebrickable(_ => fail
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            : Json("{\"name\":\"Falcon\",\"theme_id\":null,\"set_img_url\":null,\"num_parts\":7541}"));
        var (controller, db, _, list) = Scaffold(rebrickable: rebrickable);

        await controller.Create(list.Id, new CreateSetRequest("75192", 1));
        fail = false;
        await controller.Create(list.Id, new CreateSetRequest("75192", 1));

        var cached = Assert.Single(db.SetMetadatas);
        Assert.Equal("Falcon", cached.Name);
        Assert.Equal(7541, cached.PieceCount);
    }

    [Fact]
    public async Task Create_RefetchesStaleEmptyMetadata_AndFillsItIn()
    {
        var rebrickable = CreateRebrickable(_ => Json(
            "{\"name\":\"Falcon\",\"theme_id\":null,\"set_img_url\":\"https://img.com/f.jpg\",\"num_parts\":7541}"));
        var (controller, db, _, list) = Scaffold(rebrickable: rebrickable);
        db.SetMetadatas.Add(new SetMetadata { SetNumber = "75192", FetchedAt = DateTime.UtcNow.AddHours(-2) });
        await db.SaveChangesAsync();

        await controller.Create(list.Id, new CreateSetRequest("75192", 1));

        var cached = Assert.Single(db.SetMetadatas);
        Assert.Equal("Falcon", cached.Name);
        Assert.Equal("https://img.com/f.jpg", cached.ImageUrl);
        Assert.Equal("Falcon", db.LegoSets.Single().Name);
    }

    [Fact]
    public async Task Create_DoesNotRefetch_RecentEmptyMetadata()
    {
        var calls = 0;
        var rebrickable = CreateRebrickable(_ => { calls++; return Json("{\"name\":\"Falcon\"}"); });
        var (controller, db, _, list) = Scaffold(rebrickable: rebrickable);
        db.SetMetadatas.Add(new SetMetadata { SetNumber = "99999", FetchedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        await controller.Create(list.Id, new CreateSetRequest("99999", 1));

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Create_ReturnsCreated_WithCorrectSetNumber()
    {
        var (controller, db, _, list) = Scaffold();

        var result = await controller.Create(list.Id, new CreateSetRequest("42083", 3));

        Assert.IsType<CreatedAtActionResult>(result);
        var legoSet = db.LegoSets.Single();
        Assert.Equal("42083", legoSet.SetNumber);
        Assert.Equal(3, legoSet.Quantity);
    }

    [Fact]
    public async Task Create_ReportsLookupFailed_WhenRebrickableIsRateLimited()
    {
        var rebrickable = CreateRebrickable(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var (controller, _, _, list) = Scaffold(rebrickable: rebrickable);

        var result = await controller.Create(list.Id, new CreateSetRequest("75192", 1));

        var created = Assert.IsType<CreatedAtActionResult>(result);
        var doc = JsonDocument.Parse(JsonSerializer.Serialize(created.Value));
        Assert.True(doc.RootElement.GetProperty("LookupFailed").GetBoolean());
    }

    [Fact]
    public async Task Create_ReportsLookupSucceeded_WhenRebrickableAnswers()
    {
        var (controller, _, _, list) = Scaffold(); // 404 is a definitive answer

        var result = await controller.Create(list.Id, new CreateSetRequest("99999", 1));

        var created = Assert.IsType<CreatedAtActionResult>(result);
        var doc = JsonDocument.Parse(JsonSerializer.Serialize(created.Value));
        Assert.False(doc.RootElement.GetProperty("LookupFailed").GetBoolean());
    }

    // ── Refresh ──────────────────────────────────────────────────────────────

    private static async Task<LegoSet> AddBareSet(LegoListDbContext db, SetList list, string number = "75192")
    {
        var set = new LegoSet { SetListId = list.Id, SetNumber = number, Name = string.Empty, Theme = string.Empty, Quantity = 1 };
        db.LegoSets.Add(set);
        await db.SaveChangesAsync();
        return set;
    }

    [Fact]
    public async Task Refresh_ReturnsNotFound_WhenListNotOwned()
    {
        var (controller, db, _, list) = Scaffold();
        var set = await AddBareSet(db, list);

        var result = await controller.Refresh(999, set.Id);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Refresh_ReturnsNotFound_WhenSetMissing()
    {
        var (controller, _, _, list) = Scaffold();

        var result = await controller.Refresh(list.Id, 12345);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Refresh_FillsInDetails_AndCachesThem()
    {
        var rebrickable = CreateRebrickable(req => req.RequestUri!.ToString().Contains("/themes/")
            ? Json("{\"name\":\"Star Wars\"}")
            : Json("{\"name\":\"Falcon\",\"theme_id\":158,\"set_img_url\":\"https://img.com/f.jpg\",\"num_parts\":7541}"));
        var (controller, db, _, list) = Scaffold(rebrickable: rebrickable);
        var set = await AddBareSet(db, list);

        var result = await controller.Refresh(list.Id, set.Id);

        var ok = Assert.IsType<OkObjectResult>(result);
        var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        Assert.Equal("Falcon", doc.RootElement.GetProperty("Name").GetString());
        Assert.Equal(7541, doc.RootElement.GetProperty("PieceCount").GetInt32());
        Assert.True(doc.RootElement.GetProperty("Found").GetBoolean());
        var saved = db.LegoSets.Single();
        Assert.Equal("Falcon", saved.Name);
        Assert.Equal("Star Wars", saved.Theme);
        Assert.Equal("Falcon", db.SetMetadatas.Single().Name);
    }

    [Fact]
    public async Task Refresh_IgnoresTheCache_AndUpdatesAnEmptyRow()
    {
        var rebrickable = CreateRebrickable(_ => Json("{\"name\":\"Falcon\",\"theme_id\":null,\"num_parts\":7541}"));
        var (controller, db, _, list) = Scaffold(rebrickable: rebrickable);
        db.SetMetadatas.Add(new SetMetadata { SetNumber = "75192", FetchedAt = DateTime.UtcNow }); // fresh but empty
        var set = await AddBareSet(db, list);

        await controller.Refresh(list.Id, set.Id);

        Assert.Equal(7541, db.SetMetadatas.Single().PieceCount);
        Assert.Equal("Falcon", db.LegoSets.Single().Name);
    }

    [Fact]
    public async Task Refresh_Returns503_WhenRebrickableIsRateLimited()
    {
        var rebrickable = CreateRebrickable(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var (controller, db, _, list) = Scaffold(rebrickable: rebrickable);
        var set = await AddBareSet(db, list);

        var result = await controller.Refresh(list.Id, set.Id);

        var status = Assert.IsType<ObjectResult>(result);
        Assert.Equal(503, status.StatusCode);
        Assert.Empty(db.SetMetadatas);
    }

    [Fact]
    public async Task Refresh_KeepsUserEditedName_WhenRebrickableDoesNotKnowTheSet()
    {
        var (controller, db, _, list) = Scaffold(); // 404
        var set = await AddBareSet(db, list, "99999");
        set.Name = "My custom MOC";
        await db.SaveChangesAsync();

        var result = await controller.Refresh(list.Id, set.Id);

        var ok = Assert.IsType<OkObjectResult>(result);
        var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        Assert.False(doc.RootElement.GetProperty("Found").GetBoolean());
        Assert.Equal("My custom MOC", db.LegoSets.Single().Name);
    }

    // ── Move ─────────────────────────────────────────────────────────────────

    private static async Task<SetList> AddList(LegoListDbContext db, int userId, string name)
    {
        var list = new SetList { Name = name, UserId = userId };
        db.SetLists.Add(list);
        await db.SaveChangesAsync();
        return list;
    }

    private static async Task<LegoSet> AddSet(LegoListDbContext db, SetList list, string number, int quantity = 1)
    {
        var set = new LegoSet { SetListId = list.Id, SetNumber = number, Name = "Set " + number, Theme = "T", Quantity = quantity };
        db.LegoSets.Add(set);
        await db.SaveChangesAsync();
        return set;
    }

    [Fact]
    public async Task Move_MovesTheSetToTheOtherList()
    {
        var (controller, db, user, list) = Scaffold();
        var other = await AddList(db, user.Id, "Other");
        var set = await AddSet(db, list, "75192", 2);

        var result = await controller.Move(list.Id, set.Id, new MoveSetRequest(other.Id));

        var ok = Assert.IsType<OkObjectResult>(result);
        var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        Assert.Equal("Other", doc.RootElement.GetProperty("TargetListName").GetString());
        Assert.False(doc.RootElement.GetProperty("CombinedWithExisting").GetBoolean());
        var moved = db.LegoSets.Single();
        Assert.Equal(other.Id, moved.SetListId);
        Assert.Equal(2, moved.Quantity);
    }

    [Fact]
    public async Task Move_AddsQuantities_WhenTheTargetAlreadyHasTheSet()
    {
        var (controller, db, user, list) = Scaffold();
        var other = await AddList(db, user.Id, "Other");
        var set = await AddSet(db, list, "75192", 2);
        await AddSet(db, other, "75192", 3);

        var result = await controller.Move(list.Id, set.Id, new MoveSetRequest(other.Id));

        var ok = Assert.IsType<OkObjectResult>(result);
        var doc = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        Assert.True(doc.RootElement.GetProperty("CombinedWithExisting").GetBoolean());
        var remaining = db.LegoSets.Single();
        Assert.Equal(other.Id, remaining.SetListId);
        Assert.Equal(5, remaining.Quantity);
    }

    [Fact]
    public async Task Move_RejectsMovingToTheSameList()
    {
        var (controller, db, _, list) = Scaffold();
        var set = await AddSet(db, list, "75192");

        var result = await controller.Move(list.Id, set.Id, new MoveSetRequest(list.Id));

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(list.Id, db.LegoSets.Single().SetListId);
    }

    [Fact]
    public async Task Move_ReturnsNotFound_WhenTheTargetBelongsToSomeoneElse()
    {
        var (controller, db, _, list) = Scaffold();
        var other = new User { GoogleSub = "sub-2", Email = "b@b.com", CreatedAt = DateTime.UtcNow };
        db.Users.Add(other);
        await db.SaveChangesAsync();
        var theirs = await AddList(db, other.Id, "Theirs");
        var set = await AddSet(db, list, "75192");

        var result = await controller.Move(list.Id, set.Id, new MoveSetRequest(theirs.Id));

        Assert.IsType<NotFoundResult>(result);
        Assert.Equal(list.Id, db.LegoSets.Single().SetListId);
    }

    [Fact]
    public async Task Move_ReturnsNotFound_WhenTheSourceListIsNotTheirs()
    {
        var (controller, db, user, list) = Scaffold();
        var other = await AddList(db, user.Id, "Other");
        var set = await AddSet(db, list, "75192");

        var result = await controller.Move(999, set.Id, new MoveSetRequest(other.Id));

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Move_ReturnsNotFound_WhenTheSetIsNotInTheSourceList()
    {
        var (controller, db, user, list) = Scaffold();
        var other = await AddList(db, user.Id, "Other");
        var third = await AddList(db, user.Id, "Third");
        var set = await AddSet(db, third, "75192");

        var result = await controller.Move(list.Id, set.Id, new MoveSetRequest(other.Id));

        Assert.IsType<NotFoundResult>(result);
        Assert.Equal(third.Id, db.LegoSets.Single().SetListId);
    }

    [Fact]
    public async Task Move_KeepsTargetDetails_AndFillsGapsAndMergesNotes_WhenCombining()
    {
        var (controller, db, user, list) = Scaffold();
        var other = await AddList(db, user.Id, "Other");
        var set = await AddSet(db, list, "75192", 1);
        set.DisplayLocation = "Garage";
        set.PurchasePrice = 99.99m;
        set.Notes = "From the sale";
        var existing = await AddSet(db, other, "75192", 1);
        existing.Built = true;
        existing.DisplayLocation = "Shelf";
        existing.Notes = "Gift";
        await db.SaveChangesAsync();

        await controller.Move(list.Id, set.Id, new MoveSetRequest(other.Id));

        var remaining = db.LegoSets.Single();
        Assert.True(remaining.Built);
        Assert.Equal("Shelf", remaining.DisplayLocation);   // target's own value wins
        Assert.Equal(99.99m, remaining.PurchasePrice);      // gap filled from the moved copy
        Assert.Equal("Gift\n\nFrom the sale", remaining.Notes);
    }

    // ── Get / details ────────────────────────────────────────────────────────

    [Fact]
    public async Task GetAll_IncludesTheCollectionDetails()
    {
        var (controller, db, _, list) = Scaffold();
        var set = await AddSet(db, list, "75192");
        set.Built = true;
        set.DisplayLocation = "Shelf";
        set.PurchasePrice = 12.5m;
        set.Notes = "Gift";
        await db.SaveChangesAsync();

        var ok = Assert.IsType<OkObjectResult>(await controller.GetAll(list.Id));

        var item = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value)).RootElement[0];
        Assert.True(item.GetProperty("Built").GetBoolean());
        Assert.Equal("Shelf", item.GetProperty("DisplayLocation").GetString());
        Assert.Equal(12.5m, item.GetProperty("PurchasePrice").GetDecimal());
        Assert.Equal("Gift", item.GetProperty("Notes").GetString());
    }

    [Fact]
    public async Task Get_ReturnsTheSet_WithItsDetailsAndMetadata()
    {
        var (controller, db, _, list) = Scaffold();
        var set = await AddSet(db, list, "75192", 2);
        set.Notes = "Gift";
        db.SetMetadatas.Add(new SetMetadata { SetNumber = "75192", Name = "Falcon", ImageUrl = "https://img/x.jpg", PieceCount = 7541, FetchedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var ok = Assert.IsType<OkObjectResult>(await controller.Get(list.Id, set.Id));

        var body = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value)).RootElement;
        Assert.Equal(set.Id, body.GetProperty("Id").GetInt32());
        Assert.Equal(2, body.GetProperty("Quantity").GetInt32());
        Assert.Equal("Gift", body.GetProperty("Notes").GetString());
        Assert.Equal("https://img/x.jpg", body.GetProperty("ImageUrl").GetString());
        Assert.Equal(7541, body.GetProperty("PieceCount").GetInt32());
    }

    [Fact]
    public async Task Get_ReturnsNotFound_WhenListNotOwned()
    {
        var (controller, _, _, _) = Scaffold();

        Assert.IsType<NotFoundResult>(await controller.Get(999, 1));
    }

    [Fact]
    public async Task Get_ReturnsNotFound_WhenTheSetIsInAnotherList()
    {
        var (controller, db, user, list) = Scaffold();
        var other = await AddList(db, user.Id, "Other");
        var set = await AddSet(db, other, "75192");

        Assert.IsType<NotFoundResult>(await controller.Get(list.Id, set.Id));
    }

    [Fact]
    public async Task UpdateDetails_ReturnsNotFound_WhenListNotOwned()
    {
        var (controller, _, _, _) = Scaffold();

        var result = await controller.UpdateDetails(999, 1, new SetDetailsRequest(1, false, null, null, null));

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task UpdateDetails_ReturnsNotFound_WhenTheSetIsInAnotherList()
    {
        var (controller, db, user, list) = Scaffold();
        var other = await AddList(db, user.Id, "Other");
        var set = await AddSet(db, other, "75192");

        var result = await controller.UpdateDetails(list.Id, set.Id, new SetDetailsRequest(1, true, "Shelf", null, null));

        Assert.IsType<NotFoundResult>(result);
        Assert.False(db.LegoSets.Single().Built);
    }

    [Fact]
    public async Task UpdateDetails_SavesTheFields_AndLeavesRebrickableFieldsAlone()
    {
        var (controller, db, _, list) = Scaffold();
        var set = await AddSet(db, list, "75192");

        var result = await controller.UpdateDetails(list.Id, set.Id,
            new SetDetailsRequest(4, true, "  Living room  ", 149.999m, "Missing one minifig"));

        Assert.IsType<NoContentResult>(result);
        var saved = db.LegoSets.Single();
        Assert.Equal(4, saved.Quantity);
        Assert.True(saved.Built);
        Assert.Equal("Living room", saved.DisplayLocation);
        Assert.Equal(150.00m, saved.PurchasePrice);
        Assert.Equal("Missing one minifig", saved.Notes);
        Assert.Equal("Set 75192", saved.Name);
        Assert.Equal("T", saved.Theme);
        Assert.Equal("75192", saved.SetNumber);
    }

    [Fact]
    public async Task UpdateDetails_StoresBlankTextAndNoPriceAsNull()
    {
        var (controller, db, _, list) = Scaffold();
        var set = await AddSet(db, list, "75192");
        set.DisplayLocation = "Shelf";
        set.PurchasePrice = 10m;
        set.Notes = "Old";
        await db.SaveChangesAsync();

        await controller.UpdateDetails(list.Id, set.Id, new SetDetailsRequest(1, false, "   ", null, ""));

        var saved = db.LegoSets.Single();
        Assert.Null(saved.DisplayLocation);
        Assert.Null(saved.PurchasePrice);
        Assert.Null(saved.Notes);
    }

    private async Task AssertDetailsRejected(SetDetailsRequest request)
    {
        var (controller, db, _, list) = Scaffold();
        var set = await AddSet(db, list, "75192", 2);

        var result = await controller.UpdateDetails(list.Id, set.Id, request);

        Assert.IsType<BadRequestObjectResult>(result);
        var unchanged = db.LegoSets.Single();
        Assert.Equal(2, unchanged.Quantity);
        Assert.False(unchanged.Built);
        Assert.Null(unchanged.Notes);
    }

    [Fact]
    public Task UpdateDetails_RejectsQuantityBelowOne()
        => AssertDetailsRejected(new SetDetailsRequest(0, true, null, null, "x"));

    [Fact]
    public Task UpdateDetails_RejectsNegativePrice()
        => AssertDetailsRejected(new SetDetailsRequest(1, true, null, -0.01m, "x"));

    [Fact]
    public Task UpdateDetails_RejectsPriceTooLargeForTheColumn()
        => AssertDetailsRejected(new SetDetailsRequest(1, true, null, 100_000_000m, "x"));

    [Fact]
    public Task UpdateDetails_RejectsOverlongLocation()
        => AssertDetailsRejected(new SetDetailsRequest(1, true, new string('x', 256), null, "x"));

    [Fact]
    public Task UpdateDetails_RejectsOverlongNotes()
        => AssertDetailsRejected(new SetDetailsRequest(1, true, null, null, new string('x', 4001)));

    // ── Update ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Update_ReturnsNotFound_WhenListNotOwned()
    {
        var (controller, _, _, _) = Scaffold();

        var result = await controller.Update(999, 1, new SetRequest("75192", "SW", "Falcon", 1));

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Update_ReturnsNotFound_WhenSetNotFound()
    {
        var (controller, _, _, list) = Scaffold();

        var result = await controller.Update(list.Id, 999, new SetRequest("75192", "SW", "Falcon", 1));

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Update_ReturnsNoContent_AndUpdatesAllFields()
    {
        var (controller, db, _, list) = Scaffold();
        var set = new LegoSet { SetNumber = "75192", Name = "Old", Theme = "OldTheme", Quantity = 1, SetListId = list.Id };
        db.LegoSets.Add(set);
        await db.SaveChangesAsync();

        var result = await controller.Update(list.Id, set.Id, new SetRequest("75192-1", "Star Wars", "Millennium Falcon", 3));

        Assert.IsType<NoContentResult>(result);
        var updated = db.LegoSets.Find(set.Id)!;
        Assert.Equal("75192-1", updated.SetNumber);
        Assert.Equal("Star Wars", updated.Theme);
        Assert.Equal("Millennium Falcon", updated.Name);
        Assert.Equal(3, updated.Quantity);
    }

    [Fact]
    public async Task Update_ReturnsNotFound_WhenSetBelongsToOtherList()
    {
        var (controller, db, user, list) = Scaffold("sub-1");
        var otherList = new SetList { Name = "Other", UserId = user.Id };
        db.SetLists.Add(otherList);
        await db.SaveChangesAsync();
        var set = new LegoSet { SetNumber = "75192", Name = "Falcon", Theme = "SW", Quantity = 1, SetListId = otherList.Id };
        db.LegoSets.Add(set);
        await db.SaveChangesAsync();

        var result = await controller.Update(list.Id, set.Id, new SetRequest("75192", "SW", "Falcon", 1));

        Assert.IsType<NotFoundResult>(result);
    }

    // ── Delete ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Delete_ReturnsNotFound_WhenListNotOwned()
    {
        var (controller, _, _, _) = Scaffold();

        var result = await controller.Delete(999, 1);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Delete_ReturnsNotFound_WhenSetNotFound()
    {
        var (controller, _, _, list) = Scaffold();

        var result = await controller.Delete(list.Id, 999);

        Assert.IsType<NotFoundResult>(result);
    }

    [Fact]
    public async Task Delete_ReturnsNoContent_AndRemovesSet()
    {
        var (controller, db, _, list) = Scaffold();
        var set = new LegoSet { SetNumber = "75192", Name = "Falcon", Theme = "SW", Quantity = 1, SetListId = list.Id };
        db.LegoSets.Add(set);
        await db.SaveChangesAsync();

        var result = await controller.Delete(list.Id, set.Id);

        Assert.IsType<NoContentResult>(result);
        Assert.Equal(0, db.LegoSets.Count());
    }
}
