using System.Security.Cryptography;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed record MapNoteMediaView(Guid Id, Guid NoteId, string FileName, string ContentType, long SizeBytes, string Sha256, DateTimeOffset AddedAt)
{
    public bool IsVideo => ContentType.StartsWith("video/", StringComparison.Ordinal);
}

public sealed record MapNoteMediaFile(string FileName, string ContentType, Stream Content);

// Photos and videos on a map pin (04-12-26, after Urban Explorer). Kept in Overwatch:NoteMediaPath,
// never the public media library: pins are private to their owner, and so are their files. Raster
// images and common video only (an SVG can carry script), 50 MB each, 12 a pin, hashed as written.
public sealed class MapNoteMediaService(IAppDbContextFactory dbContextFactory, IConfiguration configuration, TimeProvider timeProvider)
{
    public const long MaxBytes = 50L * 1024 * 1024;
    public const int MaxPerNote = 12;

    public static readonly IReadOnlyDictionary<string, string> AllowedTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".png"] = "image/png", [".webp"] = "image/webp", [".gif"] = "image/gif",
        [".heic"] = "image/heic", [".mp4"] = "video/mp4", [".m4v"] = "video/mp4", [".mov"] = "video/quicktime", [".webm"] = "video/webm",
    };

    private string Root => configuration["Overwatch:NoteMediaPath"] ?? "/app/data/note-media";

    public async Task<IReadOnlyList<MapNoteMediaView>> ListAsync(string username, Guid noteId, CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        var rows = await db.OverwatchMapNoteMedia.AsNoTracking().Where(m => m.NoteId == noteId && m.Username == username).ToListAsync(ct);
        return rows.OrderBy(m => m.CreatedAt).Select(ToView).ToList();
    }

    // Null when the pin isn't theirs. The type comes from the file's extension, never the browser.
    public async Task<MapNoteMediaView?> AddAsync(string username, Guid noteId, string fileName, Stream content, CancellationToken ct = default)
    {
        var safeName = Path.GetFileName(fileName);
        if (!AllowedTypes.TryGetValue(Path.GetExtension(safeName), out var contentType))
            throw new InvalidOperationException("Attach a photo (JPEG, PNG, WebP, GIF, HEIC) or a video (MP4, MOV, WebM).");
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        if (!await db.OverwatchMapNotes.AnyAsync(n => n.Id == noteId && n.Username == username, ct)) return null;
        if (await db.OverwatchMapNoteMedia.CountAsync(m => m.NoteId == noteId, ct) >= MaxPerNote)
            throw new InvalidOperationException($"A pin holds up to {MaxPerNote} photos and videos.");

        var directory = Path.Combine(Root, noteId.ToString("N"));
        Directory.CreateDirectory(directory);
        var id = Guid.NewGuid();
        var path = Path.Combine(directory, id.ToString("N"));
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long size = 0;
        await using (var file = File.Create(path))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await content.ReadAsync(buffer, ct)) > 0)
            {
                size += read;
                if (size > MaxBytes)
                {
                    await file.DisposeAsync();
                    File.Delete(path);
                    throw new InvalidOperationException($"Photos and videos on a pin are limited to {MaxBytes / 1024 / 1024} MB each.");
                }
                sha.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        var entity = new OverwatchMapNoteMedia
        {
            Id = id, NoteId = noteId, Username = username, FileName = safeName.Length > 255 ? safeName[^255..] : safeName, ContentType = contentType,
            SizeBytes = size, Sha256 = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant(), StoragePath = path,
            CreatedAt = timeProvider.GetUtcNow(), CreatedBy = username,
        };
        db.OverwatchMapNoteMedia.Add(entity);
        await db.SaveChangesAsync(ct);
        return ToView(entity);
    }

    public async Task<MapNoteMediaFile?> OpenAsync(string username, Guid noteId, Guid mediaId, CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        var media = await db.OverwatchMapNoteMedia.AsNoTracking().FirstOrDefaultAsync(m => m.Id == mediaId && m.NoteId == noteId && m.Username == username, ct);
        return media is null || !File.Exists(media.StoragePath) ? null : new MapNoteMediaFile(media.FileName, media.ContentType, File.OpenRead(media.StoragePath));
    }

    public async Task<bool> DeleteAsync(string username, Guid noteId, Guid mediaId, CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        var media = await db.OverwatchMapNoteMedia.FirstOrDefaultAsync(m => m.Id == mediaId && m.NoteId == noteId && m.Username == username, ct);
        if (media is null) return false;
        db.OverwatchMapNoteMedia.Remove(media);
        await db.SaveChangesAsync(ct);
        TryDelete(media.StoragePath);
        return true;
    }

    // A deleted pin takes its files with it.
    public async Task DeleteAllAsync(string username, Guid noteId, CancellationToken ct = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(ct);
        var media = await db.OverwatchMapNoteMedia.Where(m => m.NoteId == noteId && m.Username == username).ToListAsync(ct);
        if (media.Count == 0) return;
        db.OverwatchMapNoteMedia.RemoveRange(media);
        await db.SaveChangesAsync(ct);
        foreach (var item in media) TryDelete(item.StoragePath);
        try { Directory.Delete(Path.Combine(Root, noteId.ToString("N"))); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static MapNoteMediaView ToView(OverwatchMapNoteMedia m) => new(m.Id, m.NoteId, m.FileName, m.ContentType, m.SizeBytes, m.Sha256, m.CreatedAt);
}
