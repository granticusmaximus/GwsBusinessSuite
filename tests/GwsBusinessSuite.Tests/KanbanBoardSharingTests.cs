using FluentAssertions;
using GwsBusinessSuite.Application.Boards;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// Boards K9g, sharing a board with the team (31-10-26): a Sentinel View or Edit grant on the
// board's database. Every change checks it in the service, whichever page, panel or API asked.
public sealed class KanbanBoardSharingTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private ApplicationDbContext _db = null!;
    private KanbanBoardService _boards = null!;
    private SentinelAccessService _access = null!;
    private Guid _id;
    private Guid _other;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        _db.AppUsers.AddRange(new AppUser { Username = "grant", Role = AppRoles.Admin, IsActive = true },
            new AppUser { Username = "ann", Role = AppRoles.Author, IsActive = true });
        await _db.SaveChangesAsync();
        _access = new SentinelAccessService(_db);
        _boards = new KanbanBoardService(_db, new WikiDatabaseService(_db), _access);
        _id = await _boards.CreateBoardAsync("Website relaunch", "personal", "grant");
        _other = await _boards.CreateBoardAsync("Private plans", "personal", "grant");
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task ABoardNotSharedWithSomeone_ShouldBeInvisibleAndUnchangeableToThem()
    {
        (await _boards.GetAccessAsync(_id, "ann")).Should().Be(new KanbanBoardAccess(false, false, false));
        (await _boards.ListBoardsForAsync("ann")).Should().BeEmpty();
        await _boards.Invoking(b => b.AddCardAsync(_id, null, "Sneaky", "ann")).Should().ThrowAsync<InvalidOperationException>();

        (await _boards.GetAccessAsync(_id, "grant")).IsAdmin.Should().BeTrue();
        (await _boards.ListBoardsForAsync("grant")).Should().HaveCount(2);
    }

    [Fact]
    public async Task CreatedBoards_ShouldPersistCreatorAccess_AndLegacyCreatorBoardsShouldRemainEditable()
    {
        var grant = await _db.SentinelResourcePermissions.SingleAsync(permission => permission.TargetId == _id && permission.IsDatabase && permission.Username == "grant");
        grant.AccessLevel.Should().Be(SentinelAccessLevels.FullAccess);

        // Simulate a pre-fix SentinelGPT board whose creator grant was never written.
        var board = await _db.WikiDatabases.SingleAsync(database => database.Id == _id);
        board.CreatedBy = "ann";
        _db.SentinelResourcePermissions.Remove(grant);
        await _db.SaveChangesAsync();

        (await _boards.GetAccessAsync(_id, "ann")).Should().Be(new KanbanBoardAccess(true, true, false, IsOwner: true));
    }

    [Fact]
    public async Task AViewGrant_ShouldShowOnlyThatBoard_ButChangeNothing()
    {
        var board = (await _boards.GetBoardAsync(_id))!;
        var card = await _boards.AddCardAsync(_id, board.Columns[0].OptionId, "Write the FAQ", "grant");
        await _access.SetPermissionAsync(_id, true, "ann", SentinelAccessLevels.View, "grant");

        (await _boards.GetAccessAsync(_id, "ann")).Should().Be(new KanbanBoardAccess(true, false, false));
        (await _boards.ListBoardsForAsync("ann")).Select(b => b.DatabaseId).Should().Equal(_id);
        await _boards.Invoking(b => b.MoveCardAsync(_id, card, board.Columns[1].OptionId, null, "ann"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*look at only*");
        await _boards.Invoking(b => b.RenameBoardAsync(_id, "Mine now", null, "ann")).Should().ThrowAsync<InvalidOperationException>();
        await _boards.Invoking(b => b.AddColumnAsync(_id, "Extra", null, "ann")).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task AnEditGrant_ShouldChangeCards_ButNotWhatReachesPastTheBoard()
    {
        var board = (await _boards.GetBoardAsync(_id))!;
        await _access.SetPermissionAsync(_id, true, "ann", SentinelAccessLevels.Edit, "grant");

        (await _boards.GetAccessAsync(_id, "ann")).Should().Be(new KanbanBoardAccess(true, true, false));
        var card = await _boards.AddCardAsync(_id, board.Columns[0].OptionId, "Write the FAQ", "ann");
        await _boards.MoveCardAsync(_id, card, board.Columns[1].OptionId, null, "ann");
        await _boards.CreateEpicAsync(_id, "Launch", "ann");

        await _boards.Invoking(b => b.DeleteBoardAsync(_id, "ann")).Should().ThrowAsync<InvalidOperationException>().WithMessage("Only an admin*");
        await _boards.Invoking(b => b.SetEmailTokenAsync(_id, true, "ann")).Should().ThrowAsync<InvalidOperationException>();
        await _boards.Invoking(b => b.LinkAsync(_id, card, KanbanLinkKinds.Contact, Guid.NewGuid(), "ann")).Should().ThrowAsync<InvalidOperationException>();
        await _boards.Invoking(b => b.CreateBoardAsync("Ann's", "personal", "ann")).Should().ThrowAsync<InvalidOperationException>();
        await _boards.Invoking(b => b.AddCardAsync(_other, null, "Elsewhere", "ann")).Should().ThrowAsync<InvalidOperationException>("only the board shared");
    }

    [Fact]
    public async Task TheAppsOwnActors_ShouldStillChangeBoards()
    {
        var board = (await _boards.GetBoardAsync(_id))!;
        var card = await _boards.AddCardAsync(_id, board.Columns[0].OptionId, "From a rule", "automation-engine");
        await _boards.MoveCardAsync(_id, card, board.Columns[1].OptionId, null, "automation-engine:chained");
    }

    // Private per person (03-12-26): a board is a Sentinel database, so another Admin gets no
    // more than anyone else. Before, every Admin saw and changed every board.
    [Fact]
    public async Task AnotherAdmin_ShouldNeitherSeeNorChange_SomeoneElsesBoard_UntilItIsShared()
    {
        _db.AppUsers.Add(new AppUser { Username = "bea", Role = AppRoles.Admin, IsActive = true });
        await _db.SaveChangesAsync();
        var board = (await _boards.GetBoardAsync(_id))!;

        (await _boards.GetAccessAsync(_id, "bea")).Should().Be(new KanbanBoardAccess(false, false, false));
        (await _boards.ListBoardsForAsync("bea")).Should().BeEmpty();
        await _boards.Invoking(b => b.AddCardAsync(_id, board.Columns[0].OptionId, "Sneaky", "bea")).Should().ThrowAsync<InvalidOperationException>();
        await _boards.Invoking(b => b.DeleteBoardAsync(_id, "bea")).Should().ThrowAsync<InvalidOperationException>();
        await _boards.Invoking(b => b.SetEmailTokenAsync(_id, true, "bea")).Should().ThrowAsync<InvalidOperationException>();

        await _access.SetPermissionAsync(_id, true, "bea", SentinelAccessLevels.Edit, "grant");
        (await _boards.GetAccessAsync(_id, "bea")).Should().Be(new KanbanBoardAccess(true, true, true));
        (await _boards.ListBoardsForAsync("bea")).Select(b => b.DatabaseId).Should().Equal(_id);
        await _boards.AddCardAsync(_id, board.Columns[0].OptionId, "Shared work", "bea");
        // Edit isn't ownership: only FullAccess deletes or publishes the board.
        await _boards.Invoking(b => b.DeleteBoardAsync(_id, "bea")).Should().ThrowAsync<InvalidOperationException>();
        await _boards.DeleteBoardAsync(_id, "grant");
    }

    // 12-12-26 (Grant): only the owner invites people to a board. Being invited, even with Full
    // Access, never lets you invite someone else or take another person's invitation away.
    [Fact]
    public async Task OnlyTheOwner_ShouldInvitePeopleToABoard_EvenFullAccessCannot()
    {
        _db.AppUsers.Add(new AppUser { Username = "bea", Role = AppRoles.Author, IsActive = true });
        await _db.SaveChangesAsync();
        await _access.SetPermissionAsync(_id, true, "ann", SentinelAccessLevels.FullAccess, "grant");

        (await _boards.GetAccessAsync(_id, "ann")).IsOwner.Should().BeFalse();
        await _access.Invoking(a => a.SetPermissionAsync(_id, true, "bea", SentinelAccessLevels.View, "ann"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("Only grant, who owns this*");
        await _access.Invoking(a => a.CreatePublicShareAsync(_id, true, null, false, null, "ann"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("Only grant*");
        (await _boards.GetAccessAsync(_id, "bea")).CanView.Should().BeFalse();

        await _access.SetPermissionAsync(_id, true, "bea", SentinelAccessLevels.View, "grant");
        var bea = (await _access.GetAccessAsync(_id, true)).Permissions.Single(p => p.Username == "bea");
        await _access.Invoking(a => a.RemovePermissionAsync(bea.Id, "ann")).Should().ThrowAsync<InvalidOperationException>();

        // The person invited can always leave.
        var ann = (await _access.GetAccessAsync(_id, true)).Permissions.Single(p => p.Username == "ann");
        await _access.RemovePermissionAsync(ann.Id, "ann");
        (await _boards.GetAccessAsync(_id, "ann")).CanView.Should().BeFalse();
    }

    [Fact]
    public async Task ANameThatIsntAnExactMatch_ShouldGetTheSameAccessAsThePerson_NeverFullAccess()
    {
        // Before, "ANN" matched no non-admin account and so passed as if it were an admin.
        (await _boards.GetAccessAsync(_id, "ANN")).Should().Be(new KanbanBoardAccess(false, false, false));
        (await _boards.ListBoardsForAsync("ANN")).Should().BeEmpty();
        await _boards.Invoking(b => b.RenameBoardAsync(_id, "Mine now", null, "ANN")).Should().ThrowAsync<InvalidOperationException>();

        (await _boards.GetAccessAsync(_id, "Grant")).Should().Be(new KanbanBoardAccess(true, true, true, IsOwner: true));
        (await _boards.ListBoardsForAsync("Grant")).Should().HaveCount(2);
    }

    [Fact]
    public async Task ABlankOrUnknownName_ShouldSeeNothing_AndABlankNameChangeNothing()
    {
        (await _boards.GetAccessAsync(_id, "")).Should().Be(new KanbanBoardAccess(false, false, false));
        (await _boards.ListBoardsForAsync("")).Should().BeEmpty();
        (await _boards.ListBoardsForAsync("automation-engine")).Should().BeEmpty();
        (await _boards.GetMyDayAsync("")).Cards.Should().BeEmpty();
        await _boards.Invoking(b => b.AddCardAsync(_id, null, "Nobody", "  ")).Should().ThrowAsync<InvalidOperationException>();
    }
}
