using FluentAssertions;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace GwsBusinessSuite.Tests;

// Photos and videos on Overwatch map pins (04-12-26): owner-only, raster and video only, hashed.
public sealed class MapNoteMediaServiceTests : IAsyncLifetime
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "gws-note-media-" + Guid.NewGuid().ToString("N"));
    private SqliteConnection _connection = null!;
    private Factory _factory = null!;
    private MapNoteMediaService _media = null!;
    private Guid _noteId;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options;
        _factory = new Factory(options);
        await using (var db = new ApplicationDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            var note = new OverwatchMapNote { Username = "grant", Kind = "pin", Title = "Mill" };
            db.OverwatchMapNotes.Add(note);
            await db.SaveChangesAsync();
            _noteId = note.Id;
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Overwatch:NoteMediaPath"] = _folder }).Build();
        _media = new MapNoteMediaService(_factory, config, TimeProvider.System);
    }

    public async Task DisposeAsync()
    {
        await _connection.DisposeAsync();
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Add_StoresAndHashes_ForTheOwnerOnly()
    {
        var added = await _media.AddAsync("grant", _noteId, "front.jpg", new MemoryStream([0xFF, 0xD8, 0xFF, 0x01]));
        added!.ContentType.Should().Be("image/jpeg");
        added.Sha256.Should().HaveLength(64);

        (await _media.AddAsync("someone", _noteId, "x.jpg", new MemoryStream([1]))).Should().BeNull("not their pin");
        (await _media.OpenAsync("someone", _noteId, added.Id)).Should().BeNull();
        var file = await _media.OpenAsync("grant", _noteId, added.Id);
        file!.ContentType.Should().Be("image/jpeg");
        await file.Content.DisposeAsync();

        await _media.DeleteAllAsync("grant", _noteId);
        (await _media.ListAsync("grant", _noteId)).Should().BeEmpty();
    }

    private sealed class Factory(DbContextOptions<ApplicationDbContext> options) : GwsBusinessSuite.Application.Abstractions.IAppDbContextFactory
    {
        public Task<GwsBusinessSuite.Application.Abstractions.IAppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<GwsBusinessSuite.Application.Abstractions.IAppDbContext>(new ApplicationDbContext(options));
    }

    [Theory]
    [InlineData("drawing.svg")]
    [InlineData("page.html")]
    [InlineData("noextension")]
    public async Task Add_RefusesAnythingButPhotosAndVideos(string name)
    {
        var act = () => _media.AddAsync("grant", _noteId, name, new MemoryStream([1]));
        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}
