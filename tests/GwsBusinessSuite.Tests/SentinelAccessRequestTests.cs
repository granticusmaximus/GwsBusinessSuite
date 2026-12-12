using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// F-295 request access (03-12-26): someone who can't open a page asks; whoever manages its
// sharing hears about it and approves (at a level they choose) or declines.
public sealed class SentinelAccessRequestTests : IAsyncLifetime
{
    private SqliteConnection _connection = null!;
    private DbContextOptions<ApplicationDbContext> _options = null!;
    private ApplicationDbContext _db = null!;
    private SentinelAccessRequestService _requests = null!;
    private readonly List<string> _told = [];

    private sealed class Factory(DbContextOptions<ApplicationDbContext> options) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options);
    }

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        _options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        _db = new ApplicationDbContext(_options);
        await _db.Database.EnsureCreatedAsync();
        _db.AppUsers.AddRange(new AppUser { Username = "grant", Role = AppRoles.Admin, IsActive = true },
            new AppUser { Username = "ann", Role = AppRoles.Author, IsActive = true },
            new AppUser { Username = "bea", Role = AppRoles.Author, IsActive = true });
        await _db.SaveChangesAsync();
        var notifier = new SentinelAccessRequestNotifier();
        notifier.Requested += _told.Add;
        _requests = new SentinelAccessRequestService(new Factory(_options), notifier);
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task ARequest_ShouldReachTheOwner_AndApprovalShouldOpenThePage()
    {
        var page = await new WikiService(_db).SavePageAsync(new WikiPageEditorModel { Title = "Plans" }, "grant");
        var access = new SentinelAccessService(_db);

        (await _requests.RequestAsync(page.Id, false, "ANN", "  For the launch  ")).Should().BeTrue();
        (await _requests.RequestAsync(page.Id, false, "ann", null)).Should().BeFalse("one pending request per person");
        _told.Should().Equal("grant");

        (await _requests.ListForManagerAsync("bea")).Should().BeEmpty("only people who manage the page see its requests");
        var request = (await _requests.ListForManagerAsync("grant")).Single();
        request.Requester.Should().Be("ann");
        request.Message.Should().Be("For the launch");
        request.TargetTitle.Should().Be("Plans");

        await _requests.Invoking(r => r.ApproveAsync(request.Id, SentinelAccessLevels.View, "bea")).Should().ThrowAsync<InvalidOperationException>();
        await _requests.Invoking(r => r.ApproveAsync(request.Id, SentinelAccessLevels.FullAccess, "grant")).Should().ThrowAsync<ArgumentException>();
        await _requests.ApproveAsync(request.Id, SentinelAccessLevels.Edit, "grant");

        (await access.CanAccessAsync(page.Id, false, "ann", SentinelAccessLevels.Edit)).Should().BeTrue();
        (await _requests.ListForManagerAsync("grant")).Should().BeEmpty();
        (await _requests.RequestAsync(page.Id, false, "ann", null)).Should().BeFalse("she can open it now");
    }

    // 12-12-26 (Grant): user A, and only user A, says whether user B may see A's page. Someone A gave
    // Full Access to is neither told about a request nor able to answer it.
    [Fact]
    public async Task OnlyTheOwner_ShouldHearAboutOrAnswerARequest_NotAFullAccessHolder()
    {
        var page = await new WikiService(_db).SavePageAsync(new WikiPageEditorModel { Title = "Plans" }, "grant");
        await new SentinelAccessService(_db).SetPermissionAsync(page.Id, false, "bea", SentinelAccessLevels.FullAccess, "grant");

        (await _requests.RequestAsync(page.Id, false, "ann", null)).Should().BeTrue();
        _told.Should().Equal("grant");
        (await _requests.ListForManagerAsync("bea")).Should().BeEmpty();
        (await _requests.ListForTargetAsync(page.Id, false, "bea")).Should().BeEmpty();
        var request = (await _requests.ListForManagerAsync("grant")).Single();
        await _requests.Invoking(r => r.ApproveAsync(request.Id, SentinelAccessLevels.View, "bea"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("Only the owner*");
        await _requests.Invoking(r => r.DeclineAsync(request.Id, "bea")).Should().ThrowAsync<InvalidOperationException>();
        (await new SentinelAccessService(_db).CanAccessAsync(page.Id, false, "ann", SentinelAccessLevels.View)).Should().BeFalse();
    }

    [Fact]
    public async Task ADeclinedRequest_ShouldGrantNothing()
    {
        var page = await new WikiService(_db).SavePageAsync(new WikiPageEditorModel { Title = "Private" }, "grant");
        await _requests.RequestAsync(page.Id, false, "bea", null);
        var request = (await _requests.ListForTargetAsync(page.Id, false, "grant")).Single();

        await _requests.DeclineAsync(request.Id, "grant");

        (await new SentinelAccessService(_db).CanAccessAsync(page.Id, false, "bea", SentinelAccessLevels.View)).Should().BeFalse();
        await _requests.Invoking(r => r.DeclineAsync(request.Id, "grant")).Should().ThrowAsync<InvalidOperationException>().WithMessage("*already answered*");
        await _requests.Invoking(r => r.RequestAsync(page.Id, false, "nobody", null)).Should().ThrowAsync<InvalidOperationException>();
    }
}
