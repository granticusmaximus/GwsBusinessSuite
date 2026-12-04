using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Logging;
using SkiaSharp;
using UglyToad.PdfPig;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed class FileMetadataService(ILogger<FileMetadataService> logger) : IFileMetadataService
{
    private const int MaxMetadataBytes = 64 * 1024;

    public FileMetadataReport Analyze(byte[] content, string fileName)
    {
        if (content.LongLength > IFileMetadataService.MaxBytes)
            throw new ArgumentException("Choose a file under 30 MB.", nameof(content));

        var fields = new List<MetadataField>();
        var notes = new List<string>();
        ExifReader.Exif? exif = null;
        string? ela = null;
        var kind = "Unknown";
        try
        {
            if (content is [0xFF, 0xD8, 0xFF, ..])
            {
                kind = "JPEG";
                exif = ExifReader.Read(ExifReader.FindInJpeg(content));
                ela = CreateEla(content);
                notes.Add(ela is null
                    ? "Error level analysis is unavailable for this image size or encoding."
                    : "Brighter pixels changed more when recompressed. Texture and previous compression also affect this image.");
            }
            else if (content.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            {
                kind = "PNG";
                exif = ReadPng(content, fields);
            }
            else if (content.AsSpan().StartsWith("%PDF-"u8))
            {
                kind = "PDF";
                using var document = PdfDocument.Open(content);
                var info = document.Information;
                Add(fields, "Title", info.Title);
                Add(fields, "Author", info.Author);
                Add(fields, "Subject", info.Subject);
                Add(fields, "Creator", info.Creator);
                Add(fields, "Producer", info.Producer);
                Add(fields, "Keywords", info.Keywords);
            }
            else if (content is [0x50, 0x4B, 0x03, 0x04, ..] && Path.GetExtension(fileName).ToLowerInvariant() is ".docx" or ".xlsx" or ".pptx")
            {
                kind = "Office Open XML";
                using var zip = new ZipArchive(new MemoryStream(content, writable: false));
                ReadOfficeProperties(zip, "docProps/core.xml", fields);
                ReadOfficeProperties(zip, "docProps/app.xml", fields);
            }
            else notes.Add("Metadata is supported for JPEG, PNG, PDF, DOCX, XLSX and PPTX.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            logger.LogDebug("File metadata parser declined a {Kind} file ({ErrorType}).", kind, ex.GetType().Name);
            notes.Add("Some metadata could not be read. The file may be damaged, encrypted or unsupported.");
        }
        if (exif is not null)
            foreach (var field in exif.Fields) Add(fields, field.Name, field.Value);
        return new(Path.GetFileName(fileName), kind, content.LongLength, Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(),
            fields, exif?.Latitude, exif?.Longitude, ela, notes);
    }

    private static ExifReader.Exif? ReadPng(ReadOnlySpan<byte> bytes, List<MetadataField> fields)
    {
        ExifReader.Exif? exif = null;
        for (var offset = 8; offset <= bytes.Length - 12;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(offset, 4));
            if (length > bytes.Length - offset - 12) break;
            var type = bytes.Slice(offset + 4, 4);
            var data = bytes.Slice(offset + 8, (int)length);
            if (type.SequenceEqual("IEND"u8)) break;
            if (length <= MaxMetadataBytes)
            {
                if (type.SequenceEqual("eXIf"u8)) exif ??= ExifReader.Read(data);
                if (type.SequenceEqual("tEXt"u8) && data.IndexOf((byte)0) is > 0 and <= 79)
                {
                    var split = data.IndexOf((byte)0);
                    Add(fields, Encoding.Latin1.GetString(data[..split]), Encoding.Latin1.GetString(data[(split + 1)..]));
                }
            }
            offset += 12 + (int)length;
        }
        return exif;
    }

    private static void ReadOfficeProperties(ZipArchive zip, string path, List<MetadataField> fields)
    {
        if (zip.GetEntry(path) is not { Length: > 0 and <= MaxMetadataBytes } entry) return;
        using var reader = XmlReader.Create(entry.Open(), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = MaxMetadataBytes, CloseInput = true
        });
        foreach (var property in XDocument.Load(reader).Root?.Elements() ?? [])
            if (!property.HasElements) Add(fields, property.Name.LocalName, property.Value);
    }

    private static void Add(List<MetadataField> fields, string name, string? value)
    {
        if (fields.Count >= 80 || string.IsNullOrWhiteSpace(value)) return;
        fields.Add(new(name, value.Length <= 500 ? value : value[..500]));
    }

    private static string? CreateEla(byte[] jpeg)
    {
        using var input = SKData.CreateCopy(jpeg);
        using var codec = SKCodec.Create(input);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0 ||
            (long)codec.Info.Width * codec.Info.Height > 24_000_000) return null;
        using var original = SKBitmap.Decode(codec);
        if (original is null) return null;
        var scale = Math.Min(1, 800.0 / Math.Max(original.Width, original.Height));
        using var preview = original.Resize(new SKImageInfo(Math.Max(1, (int)(original.Width * scale)),
            Math.Max(1, (int)(original.Height * scale))), new SKSamplingOptions(SKFilterMode.Linear));
        if (preview is null) return null;
        using var compressed = preview.Encode(SKEncodedImageFormat.Jpeg, 90);
        using var recompressed = SKBitmap.Decode(compressed);
        if (recompressed is null) return null;
        using var diff = new SKBitmap(preview.Width, preview.Height);
        static byte Difference(byte a, byte b) => (byte)Math.Min(255, Math.Abs(a - b) * 16);
        for (var y = 0; y < diff.Height; y++)
        for (var x = 0; x < diff.Width; x++)
        {
            var a = preview.GetPixel(x, y);
            var b = recompressed.GetPixel(x, y);
            diff.SetPixel(x, y, new SKColor(Difference(a.Red, b.Red), Difference(a.Green, b.Green), Difference(a.Blue, b.Blue)));
        }
        using var png = diff.Encode(SKEncodedImageFormat.Png, 100);
        return Convert.ToBase64String(png.ToArray());
    }
}
